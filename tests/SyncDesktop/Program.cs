using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KoiDial;
using KoiDial.History;
using KoiDial.Settings;
using KoiDial.Platform;
using System.Reflection;

internal static class Program
{
    private static void Main()
    {
        // 必须在首次访问 App 的静态字段前验证隔离。macOS 的 /private/var 和 /var 可能指向同一处。
        var home = Directory.GetCurrentDirectory();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var path in new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), local,
                     Path.GetDirectoryName(AppDataPaths.Current)! })
        {
            var marker = Path.Combine(path, ".koidial-test-home");
            Check(!OperatingSystem.IsWindows() && File.Exists(marker) && File.ReadAllText(marker) == home,
                "需要隔离的用户目录，请通过 scripts/check-sync-ui.sh 运行。");
        }
        Run(home);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string home)
    {
        AppBuilder.Configure<App>().UseSkia().WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        var folder = Directory.CreateDirectory(Path.Combine(home, "devices-test")).FullName;
        var remoteId = Guid.NewGuid().ToString("N");
        var day = DateOnly.FromDateTime(DateTime.Today);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var local = new DailyUsageRow(DailyUsageTime.FormatDay(day), "claude", "model-a", 1, 80, 0, 0, 20, 0, 20, 1000, 1, 0);
        var remote = local with { Model = "model-b", SourceId = "codex", InputTokens = 180 };
        var yesterday = remote with { Day = DailyUsageTime.FormatDay(day.AddDays(-1)), OutputTokens = 42 };
        var snapshot = new DailyUsageSnapshot(1, now, 0, [local], []);
        new DailyUsageStore(App.UsageHistory.StorePath).Save(snapshot);
        App.Settings = new CrossAppSettings(AutoUpdateCheck: false, VibrancyEnabled: false, UsageSyncEnabled: true,
            UsageSyncFolder: folder, DeviceName: "MacBook", CodexLiveEnabled: false, ChatGptQuotaEnabled: false);
        App.ApplyTheme(false);
        var other = new UsageSyncFolder(folder);
        void Publish(long time) => other.PublishAndRead(remoteId, "Windows", [remote, yesterday], 0, time, forceWrite: true);
        Publish(now);
        var state = App.RefreshUsageSyncStateAsync(snapshot).GetAwaiter().GetResult();
        Check(state.Succeeded && state.Devices.Count == 2, "两台设备");
        var main = new MainWindow();
        main.ApplyUpdatedHistory(snapshot, false);
        var settings = new SettingsWindow(main);
        CheckQuotaPage(main, settings);
        CheckAttributionDialog(main);
        settings.ShowTab("Filter");
        Check(main.ModelsForToday().Count == 2, "远端独有模型");
        Check(Text(main, "MiniTokensText") == "300", "未筛选");
        Click(settings, "SelectAllModelsButton");
        Check(Text(main, "MiniTokensText") == "300", "全选");
        var boxes = Find<StackPanel>(settings, "FilterModelList").Children.OfType<Grid>()
            .SelectMany(row => row.Children.OfType<CheckBox>()).ToArray();
        var a = boxes.Single(box => box.Tag!.ToString()!.EndsWith("model-a", StringComparison.Ordinal));
        a.IsChecked = false;
        a.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(Text(main, "MiniTokensText") == "200" && Text(main, "NowTodayInputText") == "260", "仅远端模型");
        Capture(main, "main", 560, 360);
        Capture(settings, "filter", 460, 480);
        Click(settings, "ClearModelsButton");
        Check(Text(main, "MiniTokensText") == "300", "清空");
        Console.WriteLine("全部设备、模型全选、远端单选和清空通过");

        // 使用只有调用、没有 token 的本机日志，确保不会改变下面的同步汇总。
        var project = Directory.CreateDirectory(Path.Combine(home, ".workbuddy", "projects", "demo")).FullName;
        string Call(string id, string name, object args) => System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "function_call", timestamp = now, callId = id, id, name, arguments = args
        });
        File.WriteAllLines(Path.Combine(project, "tools.jsonl"), [
            Call("a", "mcp__github__search", new {}), Call("b", "Skill", new { skill = "pdf" }),
            Call("c", "Agent", new { subagent_type = "Explore" }), Call("d", "Bash", new {}),
            Call("e", "Read", new { file_path = "/skills/documents/SKILL.md" })
        ]);
        var children = Directory.CreateDirectory(Path.Combine(project, "tools", "subagents")).FullName;
        File.WriteAllLines(Path.Combine(children, "child.jsonl"), [Call("f", "mcp__github__search", new {})]);
        App.Settings = App.Settings with { ExplicitlyEnabledLiveSources = ["workbuddy"] };
        var history = new HistoryWindow();
        history.Show();
        WaitFor(() => Find<Button>(history, "RefreshHistoryButton").IsEnabled);
        state = App.UsageSyncState!;
        Check(Text(history, "OutputValueText") == "82", "默认 7 天");
        CheckToolHistory(history, remoteId);
        other.PublishAndRead(remoteId, "Windows", [remote, yesterday], 0, now + 1, toolCalls:
        [
            new(day, "workbuddy", ToolCallKind.Mcp, "github.search", 4, 2),
            new(day.AddDays(-1), "codex", ToolCallKind.Skill, "build", 3, 1)
        ]);
        Click(history, "RefreshHistoryButton");
        WaitFor(() => Find<Button>(history, "RefreshHistoryButton").IsEnabled);
        state = App.UsageSyncState!;
        CheckSyncedTools(history, remoteId, state.LocalDeviceId);
        Directory.Move(folder, folder + ".offline");
        Click(history, "RangeTodayButton");
        Check(Text(history, "OutputValueText") == "40", "今天");
        Select(history, "SourceBox", "codex");
        Check(Text(history, "OutputValueText") == "20", "来源");
        Check(Text(history, "SourceTableCountText") == "1" && Text(history, "ModelTableCountText") == "1",
            "供应商和模型明细表跟随来源筛选");
        Select(history, "DeviceBox", remoteId);
        Click(history, "RangeYesterdayButton");
        Check(Text(history, "OutputValueText") == "42", "昨天");
        Select(history, "SourceBox", "all");
        Select(history, "DeviceBox", UsageSyncRows.AllDevices);
        Click(history, "Range7Button");
        Check(ReferenceEquals(state, App.UsageSyncState) && Find<Button>(history, "RefreshHistoryButton").IsEnabled,
            "切换日期、来源和设备不触发同步");
        SaveFrame(history, "history");
        Click(history, "RefreshHistoryButton");
        Click(history, "RangeTodayButton");
        WaitFor(() => Find<Button>(history, "RefreshHistoryButton").IsEnabled);
        Check(App.UsageSyncState is { Succeeded: false } && Text(history, "OutputValueText") == "20",
            "手动刷新重新检查离线目录，保留最新选择");
        Check(Text(history, "ToolTableCountText") == "6", "离线时工具调用只计本机");
        main.RefreshSyncedUsage();
        Check(Text(main, "MiniTokensText") == "100" && Find<TextBlock>(main, "MiniSyncWarning").IsVisible, "离线回退");
        Capture(main, "offline", 560, 360);
        Find<Control>(main, "FullScale").IsVisible = false;
        Find<Border>(main, "MiniShell").IsVisible = true;
        Capture(main, "mini-offline", 180, 54);
        Find<Border>(main, "MiniShell").IsVisible = false;
        Find<Control>(main, "FullScale").IsVisible = true;
        settings.ShowTab("Device");
        WaitFor(() => Find<Button>(settings, "SyncNowButton").IsEnabled);
        Check(Text(settings, "SyncStatusText").Contains("同步失败") && Text(settings, "SyncAdviceText").Contains("共享文件夹"),
            "目录离线时提供恢复建议");
        Capture(settings, "unavailable", 460, 480);
        Console.WriteLine("日期、来源和设备复用同一批记录，手动刷新与离线回退通过");

        Directory.Move(folder + ".offline", folder);
        var partial = Path.Combine(other.DevicesPath, "partial.json");
        File.WriteAllText(partial, "{");
        Click(settings, "SyncNowButton");
        WaitFor(() => Find<Button>(settings, "SyncNowButton").IsEnabled);
        Check(Text(settings, "SyncStatusText").Contains("部分同步"), "跳过未下载完成的文件");
        Check(Text(settings, "SyncProblemText").Contains("partial.json"), "显示异常文件");
        Check(Text(settings, "SyncDetailText").Contains("上次完整同步"), "保留完整同步时间");
        main.RefreshSyncedUsage();
        Check(Text(main, "MiniTokensText") == "300", "可读设备仍参与统计");
        Capture(settings, "partial", 460, 480);
        File.Delete(partial);
        Publish(now - 25 * 3_600_000L);
        Find<TextBox>(settings, "DeviceNameBox").Text = "未保存的名称";
        void Recheck()
        {
            Click(settings, "SyncNowButton");
            WaitFor(() => Find<Button>(settings, "SyncNowButton").IsEnabled);
            main.RefreshSyncedUsage();
        }
        Recheck();
        Check(Text(settings, "SyncStatusText").Contains("待核对") && Text(main, "MiniTokensText") == "300", "较早快照");
        Check(Find<TextBox>(settings, "DeviceNameBox").Text == "未保存的名称", "刷新保留正在输入的名称");
        Capture(settings, "older", 460, 480);
        Find<TextBox>(settings, "DeviceNameBox").Text = App.LocalDeviceName;
        Publish(now);
        Recheck();
        Check(Text(settings, "SyncStatusText") == "已同步" && !Text(settings, "SyncStatusText").Contains("台")
            && !Find<TextBlock>(main, "MiniSyncWarning").IsVisible,
            "恢复后清除旧警告");
        Capture(settings, "devices", 460, 480);
        App.ApplyTheme(true);
        other.PublishAndRead(remoteId, new string('测', 48), [remote], 0, now, forceWrite: true);
        Recheck();
        Capture(settings, "devices-dark", 460, 480);
        Capture(main, "main-dark", 560, 360);
        App.Settings = App.Settings with { UsageSyncFolder = Directory.CreateDirectory(Path.Combine(home, "other")).FullName };
        Recheck();
        Check(Text(main, "MiniTokensText") == "100" && Text(settings, "SyncStatusText") == "仅本机", "更换文件夹");
        App.Settings = App.Settings with { UsageSyncEnabled = false };
        App.RefreshUsageSyncStateAsync().GetAwaiter().GetResult();
        main.RefreshSyncedUsage();
        Check(!Find<Button>(main, "DeviceStatusButton").IsVisible, "关闭同步后隐藏状态入口");
        Console.WriteLine("部分可读、快照较早、恢复与重试通过");
        history.Close();
        App.HistoryReader.Dispose();
    }

    private static void CheckToolHistory(HistoryWindow history, string remoteId)
    {
        Click(history, "ToolTableTab");
        var panel = Find<StackPanel>(history, "BreakdownRowsPanel");
        Check(Text(history, "ToolTableCountText") == "6" && panel.Children.Count == 5
            && Text(history, "BreakdownHint").Contains("已统计 1/2 台")
            && Text(history, "BreakdownHint").Contains("子代理发起 1 次"), "旧版设备缺少工具统计，仍显示本机调用");
        SaveFrame(history, "tool-history");
        CheckChartTooltip(history);
        Click(history, "ToolMcp");
        Check(panel.Children.Count == 1 && panel.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "github.search"),
            "MCP 筛选");
        Click(history, "ToolSkill");
        Check(panel.Children.Count == 1 && panel.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "pdf"),
            "显式技能调用与读取说明分开");
        Click(history, "ToolAll");
        Click(history, "RangeYesterdayButton");
        Check(panel.Children.Count == 0, "日期筛选");
        Click(history, "Range7Button");
        Select(history, "SourceBox", "codex");
        Check(panel.Children.Count == 0, "工具调用来源筛选");
        Select(history, "SourceBox", "all");
        Select(history, "DeviceBox", remoteId);
        Check(Text(history, "ToolTableCountText") == "—" && panel.Children.Count == 0
            && Text(history, "BreakdownEmptyText").Contains("尚未提供")
            && !Find<Button>(history, "ExportButton").IsEnabled, "旧版设备不显示或导出本机调用");
        Select(history, "DeviceBox", UsageSyncRows.AllDevices);
        Click(history, "SourceTableTab");
        Check(Find<Grid>(history, "UsageHeader").IsVisible && !Find<StackPanel>(history, "ToolHeader").IsVisible,
            "切回用量明细");
        Console.WriteLine("工具调用、技能、子代理、日期和设备筛选通过");
    }

    private static void CheckSyncedTools(HistoryWindow history, string remoteId, string localId)
    {
        Click(history, "ToolTableTab");
        var panel = Find<StackPanel>(history, "BreakdownRowsPanel");
        Check(Text(history, "ToolTableCountText") == "13" && panel.Children.Count == 6
            && Text(history, "BreakdownHint").Contains("已统计 2/2 台")
            && Text(history, "BreakdownHint").Contains("子代理发起 4 次"), "本机和远端均计一次");
        SaveFrame(history, "tool-history-synced");
        Click(history, "ToolMcp");
        Check(panel.Children.Count == 1 && panel.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "6"),
            "不同设备的同名 MCP 按来源合并");
        Select(history, "DeviceBox", remoteId);
        Check(Text(history, "ToolTableCountText") == "7" && Text(history, "BreakdownHint").Contains("子代理发起 2 次")
            && Find<Button>(history, "ExportButton").IsEnabled, "单台远端设备筛选和导出");
        Click(history, "ToolAll");
        Select(history, "SourceBox", "codex");
        Check(Text(history, "ToolTableCountText") == "3", "远端来源筛选");
        Click(history, "RangeTodayButton");
        Check(Text(history, "ToolTableCountText") == "0", "远端日期筛选与旧版缺失区分");
        Select(history, "SourceBox", "all");
        Select(history, "DeviceBox", localId);
        Check(Text(history, "ToolTableCountText") == "6", "单台本机筛选");
        Select(history, "DeviceBox", UsageSyncRows.AllDevices);
        Click(history, "Range7Button");
        Click(history, "SourceTableTab");
        Console.WriteLine("工具调用跨设备合并、单设备、来源与日期筛选通过");
    }

    private static void CheckChartTooltip(HistoryWindow history)
    {
        var plot = Find<Canvas>(history, "HistoryChartCanvas");
        var layer = Find<Canvas>(history, "ChartTooltipLayer");
        void HoverToday(string frame, string detail)
        {
            history.UpdateLayout();
            var local = new Point(plot.Bounds.Width - 50, plot.Bounds.Height / 2);
            var pointer = plot.TranslatePoint(local, history)!.Value;
            history.MouseMove(pointer);
            SaveFrame(history, frame);
            var card = layer.Children.OfType<Border>().Single();
            var texts = card.GetVisualDescendants().OfType<TextBlock>().ToArray();
            Check(texts.Any(t => t.Text == "费用（API 等值）") && texts.Any(t => t.Text == detail),
                "悬浮卡片包含费用和详细统计");
            Check(!layer.IsHitTestVisible && card.Bounds.X >= 0 && card.Bounds.Right < pointer.X
                && card.Bounds.Y >= 0 && card.Bounds.Bottom <= history.ClientSize.Height
                && card.Bounds.Height >= card.DesiredSize.Height, "悬浮卡片完整显示在窗口内并避开指针");
            Check(texts.All(t => t.TranslatePoint(default, card) is { } p && p.Y >= 0
                && p.Y + t.Bounds.Height <= card.Bounds.Height), "悬浮卡片的文字行未裁切");
            history.MouseMove(new Point(12, 12));
            Dispatcher.UIThread.RunJobs();
            Check(layer.Children.Count == 0, "移出图表后清除提示");
        }

        HoverToday("tools-hover-output", "模型输出占比");
        Click(history, "ChartCostButton");
        HoverToday("tools-hover-cost", "各来源费用");
        history.Height = 710;
        HoverToday("tools-hover-tall", "各来源费用");
        history.Height = history.MinHeight;
        Click(history, "ChartOutputButton");
        Console.WriteLine("工具调用页的输出、费用悬浮卡片和窗口缩放通过");
    }

    private static void CheckQuotaPage(MainWindow main, SettingsWindow settings)
    {
        main.ShowPage("Quota");
        settings.ShowTab("Plans");
        Check(Find<Button>(main,"QuotaProvidersButton").IsEnabled && Find<StackPanel>(settings,"GeneralPage").IsVisible, "配额页的供应商管理入口");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var render = typeof(MainWindow).GetMethod("RenderQuotaPage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var quota = Find<StackPanel>(main, "QuotaList");
        string[] Titles() => quota.Children.OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
        var b = new ZaiStartPlanQuotaBucket("GLM hidden", "token", 100, 65.6, 34.4, now);
        var grant = new ZaiStartPlanQuotaSnapshot("Z.ai", "ZCODE WEEKEND BUILD", [b], now - 86400);
        var kimi = new CodingPlanResult("Kimi Code", [new("每周", 0, now + 600)]);
        var mini = new CodingPlanResult("MiniMax M Plan", [new("5 小时", 100, now + 1200)]);
        void Draw(params CodingPlanResult[] plans) => render.Invoke(main, [null, new[] {grant}, plans, now]);
        Draw(kimi, mini);
        Check(Titles().SequenceEqual(["Kimi Code","MiniMax M Plan"]), "多供应商并列且隐藏整块过期 Start Plan");
        Check(Text(main,"QuotaPageSummary") == "2 份有效配额", "摘要不含已过期卡片");
        var today = DateOnly.FromDateTime(DateTime.Now);
        var a = kimi with { AccountId = "personal", AccountName = "个人", CheckedAtUnixSeconds = now, EndsOn = today.AddDays(7) };
        var b2 = kimi with { AccountId = "work", AccountName = "工作", CheckedAtUnixSeconds = now - 40,
            Windows = [new("每周", 80, now + 1200)], EndsOn = today.AddDays(-1) };
        Draw(a,b2);
        Check(Titles().Contains("Kimi Code · 个人") && Titles().Contains("Kimi Code · 工作")
            && Titles().Any(t => t.Contains("7 天后到期") && t.Contains("更新"))
            && Titles().Any(t => t.Contains("已过，请核对")), "同供应商账号独立展示、不同更新时间、手动到期提醒");
        Capture(main,"quota-multi",560,360);
        Draw(new CodingPlanResult("MiniMax M Plan", [new("5 小时", 20, now)]));
        Check(Titles().Length == 1 && Titles()[0].StartsWith("暂无有效配额") && Text(main,"QuotaPageSummary") == "",
            "全过期清空标题、摘要和卡片");
        Check(Find<ComboBox>(settings,"PlanProviderBox").Items.Count == 6 && Find<TextBox>(settings,"PlanKeyBox").PasswordChar != '\0',
            "连接入口提供地区选择和掩码输入");
        var dir = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".zcode","v2","logs"));
        File.WriteAllText(Path.Combine(dir.FullName,"quota.log"), "[info] billing/balance 请求完成 {\"providerId\":\"account:zai-start-plan\",\"code\":0,\"payload\":{\"code\":0,\"data\":{\"balances\":[{\"total_units\":100,\"used_units\":65.6,\"expires_at\":1700000000}]}}}");
        var original = App.Settings;
        App.Settings = original with { ExplicitlyEnabledLiveSources = ["zcode"] };
        var task = (Task)typeof(MainWindow).GetMethod("ReadQuotaAsync",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(main,[false])!;
        WaitFor(() => task.IsCompleted); task.GetAwaiter().GetResult();
        Check(Titles().Single().StartsWith("暂无有效配额"), "正常刷新入口不恢复过期的本地额度");
        App.Settings = original;
        CheckAccountEditor();
        App.Settings = original;
        main.ShowPage("Now");
        Console.WriteLine("实际配额页：多供应商、过期边界、正常刷新、空态和设置入口通过");
    }

    private static void CheckAttributionDialog(MainWindow main)
    {
        var clock = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string key = new('a',64);
        var original = App.Settings;
        App.Settings = original with { CodexLiveEnabled = true };
        long seconds = clock / 1000;
        var chat = new ChatGptQuotaSnapshot("fixture","plus",true,new(35,18000,seconds+3600),null) { AccountKey = key };
        typeof(MainWindow).GetMethod("RenderQuotaPage",BindingFlags.Instance|BindingFlags.NonPublic)!
            .Invoke(main,[chat,Array.Empty<ZaiStartPlanQuotaSnapshot>(),Array.Empty<CodingPlanResult>(),seconds]);
        Check(Find<StackPanel>(main,"QuotaList").Children.OfType<Button>().Any(b=>Equals(b.Content,"确认旧用量归属")),"配额页入口可见");
        App.Settings = original;
        var type = typeof(MainWindow).GetNestedType("ConfirmationRange",BindingFlags.NonPublic)!;
        var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(type))!;
        list.Add(Activator.CreateInstance(type,clock-3600000,clock,"当前 5 小时"));
        var build = typeof(MainWindow).GetMethod("BuildAttributionDialog",BindingFlags.NonPublic|BindingFlags.Instance)!;
        var owner = new Window { Width = 400,Height = 300 };
        owner.Show();
        Window Open() => (Window)build.Invoke(main,[key,clock,list,null])!;
        T Control<T>(Window w,string name) where T : Control => w.GetVisualDescendants().OfType<T>().Single(x=>x.Name==name);
        var w = Open();
        var task=w.ShowDialog<object?>(owner);
        Dispatcher.UIThread.RunJobs();
        var choice=Control<ComboBox>(w,"AttributionRange");
        var consent=Control<CheckBox>(w,"AttributionConsent");
        var confirm=Control<Button>(w,"AttributionConfirm");
        Check(!confirm.IsEnabled,"默认没有授权");
        choice.SelectedIndex=0;
        Check(!confirm.IsEnabled,"选择时间段不能自动授权");
        consent.IsChecked=true;
        Check(confirm.IsEnabled,"勾选同账号确认后才可保存");
        choice.SelectedIndex=1;
        Check(consent.IsChecked!=true && !confirm.IsEnabled,"更改范围需要重新确认");
        Control<TextBox>(w,"AttributionFrom").Text="invalid";
        consent.IsChecked=true;
        Check(!confirm.IsEnabled,"无效自选范围不可提交");
        choice.SelectedIndex=0;
        consent.IsChecked=true;
        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(()=>task.IsCompleted);
        var result=task.GetAwaiter().GetResult();
        Check(result is not null && (long)result.GetType().GetProperty("FromMs")!.GetValue(result)! == clock-3600000L,
            "最终仅返回用户选定时间段");
        w=Open();
        var cancel=w.ShowDialog<object?>(owner);
        Dispatcher.UIThread.RunJobs();
        Control<Button>(w,"AttributionCancel").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(()=>cancel.IsCompleted);
        Check(cancel.GetAwaiter().GetResult() is null,"取消不产生归属操作");
        owner.Close();
        Console.WriteLine("历史归属弹窗选择范围、二次确认、校验和取消通过");
    }

    private static void CheckAccountEditor()
    {
        var original = App.Settings;
        App.Settings = original with { CodingPlanAccounts = [], CodingPlanProviders = [] };
        var fakeKeys = new System.Collections.Concurrent.ConcurrentDictionary<string,string>();
        Action<string,string?> writer = (id,key) =>
        {
            if (key is null) fakeKeys.TryRemove(id,out _);
            else fakeKeys[id] = key;
        };
        var ctor = typeof(SettingsWindow).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            null,[typeof(MainWindow),typeof(Action<string,string>)],null)!;
        var settings = (SettingsWindow)ctor.Invoke([null,writer]);
        settings.ShowTab("Plans");
        var box = Find<ComboBox>(settings,"PlanAccountBox");
        var name = Find<TextBox>(settings,"PlanAccountNameBox");
        var key = Find<TextBox>(settings,"PlanKeyBox");
        var date = Find<TextBox>(settings,"PlanExpiryBox");
        var block = Find<StackPanel>(settings,"CodingPlanSettings");
        void Save() { Click(settings,"ConnectPlanButton"); WaitFor(() => block.IsEnabled); }
        void Add(string label,string fakeKey)
        {
            box.SelectedIndex = 0;
            name.Text = label; key.Text = fakeKey; date.Text = "2031-01-01";
            Save();
        }
        Add("个人","fixture-one");
        Add("工作","fixture-two");
        var accounts = App.Settings.EffectiveCodingPlanAccounts.ToArray();
        Check(accounts.Length == 2 && accounts.Select(a => a.ProviderId).Distinct().Count() == 1 &&
            fakeKeys.Count == 2 && fakeKeys[accounts[0].Id] == "fixture-one" && fakeKeys[accounts[1].Id] == "fixture-two",
            "设置页能够给同一供应商添加两个账号");
        box.SelectedIndex = 1;
        Check(!Find<ComboBox>(settings,"PlanProviderBox").IsEnabled && string.IsNullOrEmpty(key.Text), "编辑账号不显示或跨供应商转移原密钥");
        name.Text = "私人"; date.Text = "bad-date"; Save();
        Check(App.Settings.EffectiveCodingPlanAccounts[0].Name == "个人", "到期日格式校验");
        date.Text = "2031-02-01"; Save();
        Check(App.Settings.EffectiveCodingPlanAccounts[0].Name == "私人" &&
            fakeKeys[accounts[0].Id] == "fixture-one", "只修改备注和到期日会保留原密钥");
        Click(settings,"RemovePlanButton"); WaitFor(() => block.IsEnabled);
        Check(App.Settings.EffectiveCodingPlanAccounts.Single().Id == accounts[1].Id &&
            fakeKeys.Count == 1 && fakeKeys.ContainsKey(accounts[1].Id), "删除账号不影响同供应商另一个账号");
        App.Settings = original;
        App.SettingsStore.Save(original);
        settings.Close();
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.FindControl<T>(name) ?? throw new Exception(name);

    private static string Text(Window window, string name) => Find<TextBlock>(window, name).Text ?? "";

    private static void Click(Window window, string name) =>
        Find<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Select(Window window, string name, string id)
    {
        var box = Find<ComboBox>(window, name);
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, id));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void WaitFor(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            Dispatcher.UIThread.RunJobs();
            if (timer.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("界面刷新超时");
            Thread.Sleep(1);
        }
    }

    private static void SaveFrame(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
        using var frame = window.CaptureRenderedFrame() ?? throw new Exception($"未渲染窗口 {name}");
        frame.Save(name + ".png");
    }

    // 只显示内容，避免触发主程序 Opened 中的定时读取、更新检查和平台集成。
    private static void Capture(Window owner, string name, int width, int height)
    {
        var content = owner.Content;
        owner.Content = null;
        var host = new Window { Width = width, Height = height, Content = content, FontFamily = owner.FontFamily };
        host.Show();
        SaveFrame(host, name);
        host.Content = null;
        host.Close();
        owner.Content = content;
    }
}
