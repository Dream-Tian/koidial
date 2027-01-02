using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using KoiDial.History;
using KoiDial.Live;

namespace KoiDial;

public partial class HistoryWindow
{
    private bool _showTools;
    private ToolCallKind? _toolFilter;
    private IReadOnlyList<DailyToolUsage> _toolDays = [];
    private IReadOnlyList<DailyToolUsage> _deviceToolDays = [];
    private string _toolScope = "";
    private string? _toolUnavailable;
    private string? _missingToolDevices;
    private bool HasToolData => _toolUnavailable == null && ToolSourceSupported && _report != null;
    private bool ToolSourceSupported => SourceFilter is not { } source || ToolUsage.Supports(source);

    private void SetToolDevices(IReadOnlyList<UsageSyncSnapshot> selected)
    {
        _deviceToolDays = ToolUsage.Merge(selected);
        var reporting = selected.Count(d => d.ToolCalls != null);
        _toolUnavailable = reporting > 0 ? null
            : selected.Any(d => d.ToolsSeparate) ? "工具调用快照暂不可用，请稍后刷新"
            : "所选设备尚未提供工具调用统计，请更新该设备上的 KoiDial 并同步";
        _toolScope = selected.Count > 1 ? $"已统计 {reporting}/{selected.Count} 台"
            : _deviceKey == UsageSyncRows.AllDevices || _deviceKey == _state?.LocalDeviceId ? "本机" : "所选设备";
        var missing = selected.Where(d => d.ToolCalls == null).Select(d => d.DeviceName).ToArray();
        _missingToolDevices = missing.Length == 0 ? null : "未提供工具调用统计的设备：" + string.Join("、", missing);
    }

    private void ToolFilter_Click(object? sender, RoutedEventArgs e)
    {
        _toolFilter = sender is Button { Tag: string tag } && Enum.TryParse<ToolCallKind>(tag, out var kind)
            ? kind : null;
        RenderBreakdownTable();
    }

    private DailyToolUsage[] SelectedToolDays() =>
        _toolDays.Where(r => _toolFilter == null || r.Kind == _toolFilter).ToArray();

    private void RenderToolTab()
    {
        ToolTableTab.Classes.Set("active", _showTools);
        ToolTabIndicator.IsVisible = _showTools;
        UsageHeader.IsVisible = !_showTools;
        ToolHeader.IsVisible = _showTools;
        if (!ExportButton.Classes.Contains("feedback-busy"))
        {
            ExportButton.IsEnabled = CanExport;
            ToolTip.SetTip(ExportButton, ExportButtonTip);
        }
        ToolTip.SetTip(BreakdownHint, _showTools ? _missingToolDevices : null);
        BreakdownHint.Text = _showTools ? _toolScope : "按当前筛选统计 · 点击表头排序";
        ToolTableCountText.Text = HasToolData
            ? _toolDays.Sum(r => r.Calls).ToString("N0") : "—";
        if (!_showTools) return;

        var counts = _toolDays.GroupBy(r => r.Kind).ToDictionary(g => g.Key, g => g.Sum(r => r.Calls));
        void Filter(Button button, ToolCallKind? kind, string label)
        {
            var count = kind == null ? counts.Values.Sum() : counts.GetValueOrDefault(kind.Value);
            button.Content = HasToolData ? $"{label}  {count:N0}" : label;
            SetActive(button, _toolFilter == kind);
        }
        Filter(ToolAll, null, "全部");
        Filter(ToolMcp, ToolCallKind.Mcp, "MCP");
        Filter(ToolSkill, ToolCallKind.Skill, "Skill");
        Filter(ToolSubagent, ToolCallKind.Subagent, "子代理启动");
        Filter(ToolRead, ToolCallKind.SkillRead, "技能文件读取");
        Filter(ToolOther, ToolCallKind.Other, "其他");

        var rows = ToolUsage.Breakdown(SelectedToolDays());
        if (rows.Count > 0)
            BreakdownHint.Text = $"{_toolScope} · 其中子代理发起 {rows.Sum(r => r.SubagentCalls):N0} 次";
        BreakdownEmptyText.IsVisible = rows.Count == 0;
        BreakdownScroll.MinHeight = rows.Count == 0 ? 48 : 0;
        BreakdownEmptyText.Text = _loadError != null ? $"读取失败：{_loadError}"
            : _loading && _report == null ? "正在统计…"
            : !ToolSourceSupported ? "暂不支持此来源的工具调用统计"
            : _toolUnavailable ?? "所选范围内没有可识别的调用";
        foreach (var row in rows)
            BreakdownRowsPanel.Children.Add(BuildToolRow(row));
    }

    private Border BuildToolRow(ToolUsageRow row)
    {
        var grid = new Grid
        {
            Height = 32, Margin = new Thickness(16, 0, 10, 0),
            ColumnDefinitions = new ColumnDefinitions(ToolColumns.ColumnDefinitions.ToString())
        };
        void Label(int column, string text, bool muted = false)
        {
            var cell = new TextBlock
            {
                Text = text, FontSize = 11.5, Margin = new Thickness(0, 0, 8, 0),
                Foreground = Brush(muted ? "AppMutedBrush" : "AppTextBrush"),
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(cell, text);
            Grid.SetColumn(cell, column);
            grid.Children.Add(cell);
        }
        Label(0, row.Name);
        Label(1, row.Kind switch
        {
            ToolCallKind.Mcp => "MCP",
            ToolCallKind.Skill => "Skill",
            ToolCallKind.SkillRead => "技能文件读取",
            ToolCallKind.Subagent => "子代理启动",
            _ => "其他"
        }, true);
        Label(2, LiveSources.DisplayName(row.SourceId));
        AddBreakdownValue(grid, 3, row.Calls.ToString("N0"));
        AddBreakdownValue(grid, 4, row.SubagentCalls.ToString("N0"), row.SubagentCalls == 0);
        return new Border
        {
            BorderBrush = Brush("AppBorderBrush"), BorderThickness = new Thickness(0, 1, 0, 0), Child = grid
        };
    }
}
