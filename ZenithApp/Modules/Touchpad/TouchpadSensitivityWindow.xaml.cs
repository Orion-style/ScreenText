using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ZenithApp.UI.Common;

namespace ZenithApp.Modules.Touchpad;

public partial class TouchpadSensitivityWindow : Window
{
    private readonly TouchpadModule _module;
    private readonly ObservableCollection<TouchpadOptionItem> _options = new();
    private bool _isClosing;
    private int _focusedIndex;

    public TouchpadSensitivityWindow(TouchpadModule module)
    {
        InitializeComponent();
        _module = module;

        _options.Add(new TouchpadOptionItem(
            TouchpadSensitivityLevel.MostSensitive,
            "1",
            "Максимальная (для игр)",
            "Мгновенный отклик без задержки при нажатии клавиш"));
        _options.Add(new TouchpadOptionItem(
            TouchpadSensitivityLevel.HighSensitivity,
            "2",
            "Высокая",
            "Быстрый отклик при лёгких касаниях"));
        _options.Add(new TouchpadOptionItem(
            TouchpadSensitivityLevel.MediumSensitivity,
            "3",
            "Средняя",
            "Сбалансированный режим (по умолчанию)"));
        _options.Add(new TouchpadOptionItem(
            TouchpadSensitivityLevel.LowSensitivity,
            "4",
            "Низкая (для печати)",
            "Максимальная защита от случайных касаний ладонью"));

        OptionsList.ItemsSource = _options;
        RefreshStatus();
    }

    public void RefreshStatus()
    {
        var status = _module.GetStatus();

        if (!status.IsTouchpadPresent)
        {
            WarningBar.Title = "Тачпад не обнаружен";
            WarningBar.Message = "Precision Touchpad не найден. Изменения будут записаны в реестр.";
            WarningBar.IsOpen = true;
        }
        else if (!status.IsTouchpadEnabled)
        {
            WarningBar.Title = "Тачпад отключён";
            WarningBar.Message = "Включите тачпад в параметрах Windows, чтобы изменения вступили в силу.";
            WarningBar.IsOpen = true;
        }
        else
        {
            WarningBar.IsOpen = false;
        }

        for (int i = 0; i < _options.Count; i++)
        {
            bool selected = _options[i].Level == status.CurrentSensitivity;
            _options[i].IsSelected = selected;
            if (selected)
            {
                _focusedIndex = i;
            }
        }
    }

    private void OnOptionClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TouchpadSensitivityLevel level)
        {
            SelectAndClose(level);
        }
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        SafeClose();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        SafeClose();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                SafeClose();
                break;

            case Key.D1:
            case Key.NumPad1:
                e.Handled = true;
                SelectAndClose(TouchpadSensitivityLevel.MostSensitive);
                break;

            case Key.D2:
            case Key.NumPad2:
                e.Handled = true;
                SelectAndClose(TouchpadSensitivityLevel.HighSensitivity);
                break;

            case Key.D3:
            case Key.NumPad3:
                e.Handled = true;
                SelectAndClose(TouchpadSensitivityLevel.MediumSensitivity);
                break;

            case Key.D4:
            case Key.NumPad4:
                e.Handled = true;
                SelectAndClose(TouchpadSensitivityLevel.LowSensitivity);
                break;

            case Key.Up:
                e.Handled = true;
                MoveSelection(-1);
                break;

            case Key.Down:
                e.Handled = true;
                MoveSelection(1);
                break;

            case Key.Enter:
            case Key.Space:
                e.Handled = true;
                if (_focusedIndex >= 0 && _focusedIndex < _options.Count)
                {
                    SelectAndClose(_options[_focusedIndex].Level);
                }
                break;
        }
    }

    private void MoveSelection(int delta)
    {
        _focusedIndex = (_focusedIndex + delta + _options.Count) % _options.Count;
        for (int i = 0; i < _options.Count; i++)
        {
            _options[i].IsSelected = i == _focusedIndex;
        }
    }

    private void SelectAndClose(TouchpadSensitivityLevel level)
    {
        _module.ApplySensitivity(level, out _);
        SafeClose();
    }

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        Close();
    }

    public sealed class TouchpadOptionItem : ViewModelBase
    {
        private bool _isSelected;

        public TouchpadOptionItem(
            TouchpadSensitivityLevel level,
            string shortcutNumber,
            string title,
            string subtitle)
        {
            Level = level;
            ShortcutNumber = shortcutNumber;
            Title = title;
            Subtitle = subtitle;
        }

        public TouchpadSensitivityLevel Level { get; }
        public string ShortcutNumber { get; }
        public string Title { get; }
        public string Subtitle { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }
    }
}
