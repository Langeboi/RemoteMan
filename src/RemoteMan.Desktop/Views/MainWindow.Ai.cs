using System.ComponentModel;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RemoteMan.App.ViewModels;
using RemoteMan.Desktop.Platform;

namespace RemoteMan.Desktop.Views;

/// <summary>The AI button in the title bar and the AI apps box (MCP) under it.</summary>
public partial class MainWindow
{
    private McpViewModel? _ai;
    private Integrations.McpWindow? _aiWindow;

    private void SetUpAi()
    {
        var ai = _ai = new McpViewModel(_settings, _vm) { StatusMessage = m => _vm.Message = m };
        ai.PropertyChanged += OnAiChanged;
        ai.Reload();
        ShowAiState();
        Closed += (_, _) => ai.Dispose();
    }

    private void OnAiChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(McpViewModel.Enabled) or nameof(McpViewModel.IsLive) or nameof(McpViewModel.StatusText)) ShowAiState();
    }

    private void ShowAiState()
    {
        if (_ai is null) return;
        AiDot.IsVisible = _ai.Enabled;
        AiDot.Fill = AvaloniaThemes.GetBrush(_ai.IsLive ? "Ok" : "Faint");
        Avalonia.Controls.ToolTip.SetTip(AiButton, $"AI apps (Ctrl+Shift+A). {_ai.StatusText}");
    }

    private void OnAiButton(object? sender, RoutedEventArgs e) => ToggleAi();

    /// <summary>Opens the AI apps box under the AI button, or hides it.</summary>
    internal void ToggleAi()
    {
        if (_ai is null) return;
        _aiWindow ??= new Integrations.McpWindow(_ai);
        if (_aiWindow.IsVisible) _aiWindow.HideBox();
        else _aiWindow.ShowUnder(AiButton, this);
    }

    /// <summary>After the setup window: MCP may have been switched on or off.</summary>
    private void ReloadAi() => Dispatcher.UIThread.Post(() => _ai?.Reload());
}
