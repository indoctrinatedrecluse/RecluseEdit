using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RecluseEdit.Core.Models;

namespace RecluseEdit.UI.Controls;

public partial class WebConsoleControl : UserControl
{
    private const int MaxLogEntries = 2000;
    private readonly ObservableCollection<ConsoleLogItem> _allLogs = [];
    private readonly ObservableCollection<ConsoleLogItem> _filteredLogs = [];
    private readonly List<string> _replHistory = [];
    private int _replHistoryIndex = -1;
    private string _currentFilter = "All";
    private string _searchQuery = string.Empty;

    /// <summary>
    /// Callback wired by MainWindow to evaluate JavaScript expressions in the active browser tab.
    /// </summary>
    public Func<string, Task<string>>? EvaluateJavaScriptCallback { get; set; }

    public WebConsoleControl()
    {
        InitializeComponent();
        LogListBox.ItemsSource = _filteredLogs;
    }

    public void AddLog(ConsoleLogItem item)
    {
        if (_allLogs.Count >= MaxLogEntries)
        {
            var removed = _allLogs[0];
            _allLogs.RemoveAt(0);
            _filteredLogs.Remove(removed);
        }

        _allLogs.Add(item);
        if (MatchesFilter(item))
        {
            _filteredLogs.Add(item);
            LogListBox.ScrollIntoView(item);
        }
        UpdateCount();
    }

    private bool MatchesFilter(ConsoleLogItem item)
    {
        if (_currentFilter == "Info" && item.Level != ConsoleLogLevel.Info) return false;
        if (_currentFilter == "Warn" && item.Level != ConsoleLogLevel.Warn) return false;
        if (_currentFilter == "Error" && item.Level != ConsoleLogLevel.Error) return false;

        if (!string.IsNullOrWhiteSpace(_searchQuery) &&
            !item.Message.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private void RefreshFilteredList()
    {
        _filteredLogs.Clear();
        foreach (var item in _allLogs.Where(MatchesFilter))
        {
            _filteredLogs.Add(item);
        }
        UpdateCount();
    }

    private void UpdateCount()
    {
        CountLabel.Text = $"{_filteredLogs.Count} item{(_filteredLogs.Count == 1 ? "" : "s")}";
    }

    private async void OnReplKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Up)
        {
            if (_replHistory.Count > 0)
            {
                _replHistoryIndex = Math.Max(0, _replHistoryIndex == -1 ? _replHistory.Count - 1 : _replHistoryIndex - 1);
                ReplInput.Text = _replHistory[_replHistoryIndex];
                ReplInput.CaretIndex = ReplInput.Text.Length;
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Down)
        {
            if (_replHistory.Count > 0 && _replHistoryIndex >= 0)
            {
                _replHistoryIndex++;
                if (_replHistoryIndex >= _replHistory.Count)
                {
                    _replHistoryIndex = -1;
                    ReplInput.Text = string.Empty;
                }
                else
                {
                    ReplInput.Text = _replHistory[_replHistoryIndex];
                    ReplInput.CaretIndex = ReplInput.Text.Length;
                }
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var code = ReplInput.Text.Trim();
            if (string.IsNullOrEmpty(code)) return;

            _replHistory.Add(code);
            _replHistoryIndex = -1;
            ReplInput.Clear();

            AddLog(new ConsoleLogItem
            {
                Level = ConsoleLogLevel.Debug,
                Message = $"> {code}",
                Timestamp = DateTime.Now,
                Source = "REPL"
            });

            if (EvaluateJavaScriptCallback != null)
            {
                var result = await EvaluateJavaScriptCallback(code);
                AddLog(new ConsoleLogItem
                {
                    Level = result.StartsWith("Error:", StringComparison.Ordinal) ? ConsoleLogLevel.Error : ConsoleLogLevel.Info,
                    Message = $"< {result}",
                    Timestamp = DateTime.Now,
                    Source = "REPL"
                });
            }
            else
            {
                AddLog(new ConsoleLogItem
                {
                    Level = ConsoleLogLevel.Warn,
                    Message = "Open the Inbuilt Browser / Live Preview (Ctrl+Shift+V) to evaluate JavaScript.",
                    Timestamp = DateTime.Now,
                    Source = "REPL"
                });
            }
        }
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string filter)
        {
            _currentFilter = filter;
            RefreshFilteredList();
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = SearchBox.Text;
        RefreshFilteredList();
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _allLogs.Clear();
        _filteredLogs.Clear();
        UpdateCount();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_filteredLogs.Count == 0) return;

        var sb = new StringBuilder();
        foreach (var item in _filteredLogs)
        {
            sb.AppendLine($"[{item.FormattedTime}] [{item.BadgeText}] {item.Message}");
        }

        Clipboard.SetText(sb.ToString());
    }
}
