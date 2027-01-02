using Avalonia.Automation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using KoiDial.Live;
using KoiDial.Platform;
using System.Globalization;

namespace KoiDial;

public partial class MainWindow
{
    private bool _confirmingHistory;
    private sealed record ConfirmationRange(long FromMs, long ToMs, string Label)
    {
        public override string ToString() => Label;
    }
    private sealed record ConfirmationDecision(bool Revoke, long FromMs = 0, long ToMs = 0);

    private void AddHistoryAttributionAction(ChatGptQuotaSnapshot chat, long now)
    {
        if (!chat.LoggedIn || chat.AccountKey is not { } key || !App.Settings.CodexLiveEnabled) return;
        var hasManual = App.QuotaAttribution.ManualRanges(key, now * 1000).Count > 0;
        var button = new Button
        {
            Content = hasManual ? "管理手动归属" : "确认旧用量归属",
            FontSize = 10, Padding = new Thickness(8, 3), HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(4, 1, 4, 6)
        };
        button.Classes.Add("segment");
        AutomationProperties.SetName(button, hasManual ? "管理手动归属" : "确认旧用量归属");
        button.Click += async (_, _) => await ConfirmHistoryAsync(chat);
        QuotaList.Children.Add(button);
    }

    private async Task ConfirmHistoryAsync(ChatGptQuotaSnapshot chat)
    {
        if (_confirmingHistory) return;
        _confirmingHistory = true;
        try
        {
            if (chat.AccountKey is not { } key || !SameAttributionAccount(key))
            {
                await ShowAttributionMessageAsync("当前官方账号已更改，请刷新配额。");
                return;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            App.ObserveQuotaAccount(App.Settings);
            var ranges = new List<ConfirmationRange>();
            foreach (var window in new[] { chat.Primary, chat.Secondary })
            {
                if (window?.WindowSeconds is not { } seconds || seconds <= 0 || seconds > 30 * 86400L ||
                    window.ResetAtUnixSeconds is not { } reset || reset <= now / 1000 || reset > 253402300799L)
                    continue;
                long from = (reset - seconds) * 1000L;
                if (from > 0 && from < now)
                    ranges.Add(new(from, now, "当前 " + ShortWindowLabel(seconds)));
            }

            HistoryReadResult? history = null;
            try { history = await App.HistoryReader.ReadCodexQuotaHistoryAsync(now); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                System.Diagnostics.Trace.WriteLine("手动归属预览未读取：" + e.GetType().Name);
            }
            if (!SameAttributionAccount(key))
            {
                await ShowAttributionMessageAsync("读取期间账号已更改，请重新刷新配额。");
                return;
            }

            var result = await ShowAttributionDialogAsync(key, now, ranges, history);
            if (result is null) return;
            if (!SameAttributionAccount(key))
            {
                await ShowAttributionMessageAsync("确认期间账号已更改，未修改归属。");
                return;
            }
            App.ObserveQuotaAccount(App.Settings);
            string? error;
            bool saved = result.Revoke
                ? App.QuotaAttribution.TryRevokeHistory(key, out error)
                : App.QuotaAttribution.TryConfirmHistory(key, result.FromMs, result.ToMs,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out error);
            if (!saved)
            {
                await ShowAttributionMessageAsync(error ?? "归属未更新，请重试。");
                return;
            }

            // Confirming and revoking both invalidate the cached ledger revision; synchronize
            // immediately so other devices do not keep a revoked amount from our last snapshot.
            ++_quotaReadVersion;
            var sync = await App.RefreshUsageSyncStateAsync(forceWrite: true, recheck: true);
            await ReadQuotaAsync();
            if (sync.Enabled && !sync.Succeeded)
                await ShowAttributionMessageAsync("本机归属已保存，但多设备同步失败。其他设备的金额暂未更新，请稍后重试同步。");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine("手动归属失败：" + e.GetType().Name);
            await ShowAttributionMessageAsync("归属或刷新遇到错误，请查看配额后重试。");
        }
        finally { _confirmingHistory = false; }
    }

    private static bool SameAttributionAccount(string key) =>
        App.Settings.ChatGptQuotaEnabled && App.Settings.CodexLiveEnabled &&
        ChatGptQuotaClient.CurrentAccountKey == key;

    private static string AttributionTime(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private Window AttributionWindow(string title, Control child, double width) => new()
    {
        Title = title, Width = width, SizeToContent = SizeToContent.Height,
        MaxHeight = 660, CanResize = false, ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily,
        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = child
        }
    };

    private async Task ShowAttributionMessageAsync(string message)
    {
        var panel = new StackPanel { Margin = new Thickness(18), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var ok = new Button { Content = "知道了", HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(ok);
        var w = AttributionWindow("历史用量归属", panel, 370);
        ok.Click += (_, _) => w.Close();
        await w.ShowDialog(this);
    }

    private Task<ConfirmationDecision?> ShowAttributionDialogAsync(string key, long now,
        List<ConfirmationRange> ranges, HistoryReadResult? history) =>
        BuildAttributionDialog(key, now, ranges, history).ShowDialog<ConfirmationDecision?>(this);

    private Window BuildAttributionDialog(string key, long now, List<ConfirmationRange> ranges, HistoryReadResult? history)
    {
        var panel = new StackPanel { Margin = new Thickness(18), Spacing = 9 };
        TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        panel.Children.Add(new TextBlock { Text = "确认旧用量归属", FontSize = 17 });
        panel.Children.Add(Note("仅处理本机旧 Codex 用量。请选择你确定全程使用当前 ChatGPT 官方账号、没有混用其他账号或转发/API Key 的时间段。不确定就取消。已有其他账号归属的时间段不会被覆盖。"));
        var choices = new ComboBox { Name = "AttributionRange", ItemsSource = ranges.Select(x => x.Label).Append("自定义时间段").ToArray(),
            SelectedIndex = -1, HorizontalAlignment = HorizontalAlignment.Stretch };
        panel.Children.Add(choices);
        var starts = new TextBox { Name = "AttributionFrom", Watermark = "yyyy-MM-dd HH:mm:ss" };
        var ends = new TextBox { Name = "AttributionTo", Watermark = "yyyy-MM-dd HH:mm:ss" };
        var rangeEditor = new StackPanel { Spacing = 4 };
        rangeEditor.Children.Add(Note("起始时间（本机时区）"));
        rangeEditor.Children.Add(starts);
        rangeEditor.Children.Add(Note("结束时间（本机时区）"));
        rangeEditor.Children.Add(ends);
        rangeEditor.IsVisible = false;
        panel.Children.Add(rangeEditor);
        var preview = Note("请选择时间段。");
        panel.Children.Add(preview);
        var confirmCheck = new CheckBox { Name = "AttributionConsent", Content = Note("我确认所选时段的本机官方 Codex 用量属于当前账号。") };
        panel.Children.Add(confirmCheck);
        panel.Children.Add(Note("金额按 API 价格折算，不是实际账单；启用多设备同步后，已确认的用量会同步到同账号设备。可随时撤销手动确认。"));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Name = "AttributionCancel", Content = "取消" };
        var confirm = new Button { Name = "AttributionConfirm", Content = "确认归属", IsEnabled = false };
        actions.Children.Add(cancel);
        actions.Children.Add(confirm);
        var existing = App.QuotaAttribution.ManualRanges(key, now);
        Button? revoke = null;
        if (existing.Count > 0)
        {
            panel.Children.Add(Note("本机已手动确认的时段：" + "\n" + string.Join("\n",
                existing.Take(4).Select(x => AttributionTime(x.FromMs) + " 至 " + AttributionTime(x.ToMs))) +
                (existing.Count > 4 ? $"\n另有 {existing.Count - 4} 个时段" : "")));
            revoke = new Button { Name = "AttributionRevoke", Content = "撤销本账号全部手动归属", FontSize = 11 };
            panel.Children.Add(revoke);
        }
        panel.Children.Add(actions);
        var w = AttributionWindow("历史用量归属", panel, 470);

        long? Parse(string? t)
        {
            if (!DateTime.TryParseExact(t, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                || TimeZoneInfo.Local.IsInvalidTime(dt) || TimeZoneInfo.Local.IsAmbiguousTime(dt)) return null;
            try { return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt)).ToUnixTimeMilliseconds(); }
            catch (ArgumentException) { return null; }
        }
        ConfirmationRange? GetRange()
        {
            var selected = choices.SelectedIndex;
            if (selected >= 0 && selected < ranges.Count) return ranges[selected];
            if (selected != ranges.Count || Parse(starts.Text) is not { } from || Parse(ends.Text) is not { } to ||
                from < Math.Max(1, now - CodexQuotaAttribution.RetentionMs) || from >= to || to > now)
                return null;
            return new(from, to, "自定义时间段");
        }
        void Update()
        {
            var selected = GetRange();
            confirm.IsEnabled = selected is not null && confirmCheck.IsChecked == true;
            if (selected is not { } range)
            {
                preview.Text = "请选择时间段，或输入最近 30 天内有效的起止时间（不能包含未来时间）。";
                return;
            }
            var count = history?.Responses.Count(r => r.SourceId == LiveSources.Codex &&
                (string.IsNullOrWhiteSpace(r.ProviderId) || r.ProviderId.ToLowerInvariant() is "openai" or "openai-codex" or "chatgpt") &&
                (r.StartMs ?? r.EndMs) >= range.FromMs && r.EndMs <= range.ToMs &&
                !App.QuotaAttribution.Covers(key, r.StartMs ?? r.EndMs, r.EndMs));
            preview.Text = AttributionTime(range.FromMs) + " 至 " + AttributionTime(range.ToMs) +
                (count is { } n ? $"\n当前索引中可能补计的旧用量记录：{n} 条（不代表都可计价）。" : "\n暂未读到记录数量。");
        }
        choices.SelectionChanged += (_, _) =>
        {
            confirmCheck.IsChecked = false;
            rangeEditor.IsVisible = choices.SelectedIndex == ranges.Count;
            if (rangeEditor.IsVisible && string.IsNullOrEmpty(starts.Text))
            {
                starts.Text = AttributionTime(ranges.FirstOrDefault()?.FromMs ?? now - 3600_000);
                ends.Text = AttributionTime(now);
            }
            Update();
        };
        starts.TextChanged += (_, _) => { confirmCheck.IsChecked = false; Update(); };
        ends.TextChanged += (_, _) => { confirmCheck.IsChecked = false; Update(); };
        confirmCheck.IsCheckedChanged += (_, _) => Update();
        cancel.Click += (_, _) => w.Close();
        confirm.Click += (_, _) =>
        {
            if (confirmCheck.IsChecked == true && GetRange() is { } range)
                w.Close(new ConfirmationDecision(false, range.FromMs, range.ToMs));
        };
        if (revoke is not null) revoke.Click += (_, _) => w.Close(new ConfirmationDecision(true));
        return w;
    }
}
