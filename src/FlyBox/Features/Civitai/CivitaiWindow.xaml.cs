using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FlyBox;

public partial class CivitaiWindow : Window
{
    sealed class CreatorRow
    {
        public required string Username { get; init; }
        public required string Detail { get; init; }
        public required bool Starred { get; init; }
        public required int FileCount { get; init; }
        public required string LocalFolder { get; init; }
        public string StarGlyph => Starred ? "★" : "☆";
        public Brush StarBrush => Starred ? new SolidColorBrush(Color.FromRgb(250, 173, 20)) : (Brush)Application.Current.FindResource("MutedBrush");
        public Visibility FolderVisibility => string.IsNullOrEmpty(LocalFolder) ? Visibility.Collapsed : Visibility.Visible;
    }

    readonly App app;
    readonly CivitaiOptions options;
    readonly CancellationTokenSource lifetime = new();
    List<CivitaiCreator> creators = [];
    Dictionary<string, DbCreatorSummary> dbSummaries = new(StringComparer.OrdinalIgnoreCase);
    CivitaiDb? db;
    CancellationTokenSource? fetching;
    CancellationTokenSource? syncing;
    bool verifying;

    internal bool Busy => fetching != null || syncing != null || verifying;

    internal CivitaiWindow(App owner)
    {
        app = owner;
        options = app.Settings.Civitai;
        InitializeComponent();

        // 若首次使用且尚未配置，但本机存在旧版 CivitaiSyncTool 配置，自动预填方便开箱即用。
        if (string.IsNullOrWhiteSpace(options.ApiKey) && string.IsNullOrWhiteSpace(options.Username))
        {
            const string defaultLegacy = @"E:\Soft\CivitaiSyncTool\config.ini";
            if (File.Exists(defaultLegacy))
            {
                var legacy = CivitaiLibrary.ReadLegacyIni(defaultLegacy);
                if (legacy.Ok)
                {
                    options.Username = legacy.Username;
                    options.ApiKey = legacy.ApiKey;
                    if (!string.IsNullOrWhiteSpace(legacy.DataFolder)) options.DataFolder = legacy.DataFolder;
                    app.Save();
                }
            }
        }

        creators = CivitaiLibrary.LoadCache(app.Root);
        SyncSettingsFields();
        FollowingTab.IsChecked = true;
        Closing += (_, e) => { if (!lifetime.IsCancellationRequested) { e.Cancel = true; Hide(); } };
        _ = ReloadLocalStatsAsync();
    }

    internal void Reveal()
    {
        SyncSettingsFields();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Desktop.SetForegroundWindow(this.Handle());
        _ = ReloadLocalStatsAsync();
    }

    internal void Terminate()
    {
        lifetime.Cancel();
        fetching?.Cancel();
        syncing?.Cancel();
    }

    void Navigate(object sender, RoutedEventArgs e)
    {
        if (SettingsPage == null) return;
        bool isFollowing = sender == FollowingTab;
        FollowingPage.Visibility = isFollowing ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = isFollowing ? Visibility.Collapsed : Visibility.Visible;
        Heading.Text = isFollowing ? "关注列表" : "账号与设置";
        if (!isFollowing) SyncSettingsFields();
    }

    void GoSettings(object sender, RoutedEventArgs e) => SettingsTab.IsChecked = true;

    void SyncSettingsFields()
    {
        ApiKeyBox.Text = options.ApiKey;
        UsernameBox.Text = options.Username;
        DataFolderLabel.Text = string.IsNullOrWhiteSpace(options.DataFolder) ? "未设置（点击右侧选择本地图库目录）" : options.DataFolder;
        SetupBanner.Visibility = string.IsNullOrWhiteSpace(options.Username) && string.IsNullOrWhiteSpace(options.ApiKey)
            ? Visibility.Visible : Visibility.Collapsed;
        OpenDataButton.Visibility = !string.IsNullOrWhiteSpace(options.DataFolder) && Directory.Exists(options.DataFolder)
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateSidebar();
    }

    void UpdateSidebar()
    {
        int totalFiles = dbSummaries.Values.Sum(s => s.FileCount);
        int totalIgnored = dbSummaries.Values.Sum(s => s.IgnoredCount);
        string user = string.IsNullOrWhiteSpace(options.Username) ? "未登录" : options.Username;
        SideSummary.Text = $"账号   {user}\n关注   {creators.Count} 位\n本地   {totalFiles} 份媒体" +
            (totalIgnored > 0 ? $"\n已屏蔽   {totalIgnored} 份" : "");
    }

    CivitaiDb? EnsureDb()
    {
        if (string.IsNullOrWhiteSpace(options.DataFolder)) return null;
        if (db != null && string.Equals(Path.GetDirectoryName(db.Path), options.DataFolder, StringComparison.OrdinalIgnoreCase))
            return db;
        try { db = new CivitaiDb(options.DataFolder); return db; }
        catch { return null; }
    }

    async Task ReloadLocalStatsAsync(bool forceImport = false)
    {
        string folder = options.DataFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            dbSummaries = new(StringComparer.OrdinalIgnoreCase);
            UpdateSidebar();
            RefreshList();
            return;
        }
        var activeDb = EnsureDb();
        if (activeDb == null) return;

        bool needImport = forceImport || activeDb.IsEmpty();
        if (needImport)
            Status.Text = "正在初始化 flybox.db 并导入现有图库索引…";

        var result = await Task.Run(() =>
        {
            (int Creators, int Records, int Files)? imported = null;
            if (needImport) imported = activeDb.ImportLegacyFolder();
            return (imported, activeDb.GetCreatorSummaries());
        });
        if (lifetime.IsCancellationRequested) return;
        dbSummaries = result.Item2;
        if (result.imported is { } imp && (imp.Records > 0 || forceImport))
            Status.Text = $"flybox.db 索引就绪：导入 {imp.Creators} 位画师、{imp.Records} 条记录、{imp.Files} 份本地媒体。";
        UpdateSidebar();
        RefreshList();
    }

    void RefreshList()
    {
        if (CreatorList == null) return;
        string query = SearchBox?.Text?.Trim() ?? "";
        int filter = FilterBox?.SelectedIndex ?? 0;
        var starred = new HashSet<string>(options.Starred ?? [], StringComparer.OrdinalIgnoreCase);

        var rows = creators.Select(c =>
        {
            dbSummaries.TryGetValue(c.Username, out var st);
            int files = st?.FileCount ?? 0;
            int total = st?.TotalCount ?? 0;
            int ignored = st?.IgnoredCount ?? 0;
            string detail = files > 0
                ? $"本地 {files} 份" + (total > 0 ? $"   ·   记录 {total}" : "") + (ignored > 0 ? $"   ·   忽略 {ignored}" : "")
                : (total > 0 ? $"本地 0 份   ·   记录 {total}" : "本地尚未下载");
            if (!string.IsNullOrWhiteSpace(st?.LastSyncAt)) detail += $"   ·   更新 {st.LastSyncAt}";
            string creatorDir = string.IsNullOrWhiteSpace(options.DataFolder) ? "" : Path.Combine(options.DataFolder, c.Username);
            return new CreatorRow
            {
                Username = c.Username,
                Detail = detail,
                Starred = starred.Contains(c.Username),
                FileCount = files,
                LocalFolder = Directory.Exists(creatorDir) ? creatorDir : ""
            };
        });

        if (query.Length > 0)
            rows = rows.Where(r => r.Username.Contains(query, StringComparison.OrdinalIgnoreCase));
        if (filter == 1)
            rows = rows.Where(r => r.Starred);
        else if (filter == 2)
            rows = rows.Where(r => r.FileCount > 0);

        var list = rows
            .OrderByDescending(r => r.Starred)
            .ThenByDescending(r => r.FileCount > 0)
            .ThenBy(r => r.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();

        CreatorList.ItemsSource = list;
        bool empty = list.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty && fetching == null)
        {
            EmptyTitle.Text = creators.Count == 0 ? "暂无关注列表" : "没有匹配的画师";
            EmptyHint.Text = creators.Count == 0
                ? "点击右上角「刷新关注列表」从 civitai.red 拉取你关注的画师。"
                : "尝试清空搜索词或切换筛选条件。";
        }
        CountLabel.Text = creators.Count > 0 ? $"关注的画师   ·   {list.Count} / {creators.Count}" : "关注的画师";
        int downloadedCreators = creators.Count(c => dbSummaries.TryGetValue(c.Username, out var s) && s.FileCount > 0);
        StatsBadge.Text = creators.Count > 0 ? $"本地已有图 {downloadedCreators} 位   ·   ★ {starred.Count} 位" : "";
    }

    void SearchChanged(object sender, TextChangedEventArgs e) => RefreshList();
    void FilterChanged(object sender, SelectionChangedEventArgs e) => RefreshList();

    async void RefreshFollowing(object sender, RoutedEventArgs e)
    {
        if (fetching != null) { fetching.Cancel(); return; }
        if (string.IsNullOrWhiteSpace(options.Username) && string.IsNullOrWhiteSpace(options.ApiKey))
        {
            SettingsTab.IsChecked = true;
            Status.Text = "请先配置 Civitai API Key 或用户名。";
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        fetching = cts;
        RefreshButton.Content = "停止拉取";
        EmptyTitle.Text = "正在拉取关注列表…";
        EmptyHint.Text = "正在连接 civitai.red 获取你关注的画师，请稍候。";
        Status.Text = "正在连接 civitai.red 拉取关注列表…";

        try
        {
            var client = new CivitaiClient(app.Settings.Media);
            if (string.IsNullOrWhiteSpace(options.Username) && !string.IsNullOrWhiteSpace(options.ApiKey))
            {
                var verify = await client.VerifyKeyAsync(options.ApiKey, cts.Token);
                if (!verify.Ok) { Status.Text = verify.Message; return; }
                options.Username = verify.Username;
                app.Save();
                SyncSettingsFields();
            }

            var progress = new Progress<(int Page, int TotalPages, int Count)>(p =>
            {
                Status.Text = $"正在拉取关注列表：第 {p.Page} / {p.TotalPages} 页（已获取 {p.Count} 位画师）…";
                EmptyHint.Text = Status.Text;
            });
            var list = await client.FetchFollowingAsync(options.Username, options.ApiKey, progress, cts.Token);
            creators = list;
            CivitaiLibrary.SaveCache(app.Root, creators);
            EnsureDb()?.UpsertFollowing(creators);
            Status.Text = $"已更新关注列表，共 {creators.Count} 位画师。";
            UpdateSidebar();
            RefreshList();
        }
        catch (OperationCanceledException)
        {
            Status.Text = "已停止拉取关注列表。";
        }
        catch (Exception ex)
        {
            Status.Text = "拉取失败：" + ex.Message;
        }
        finally
        {
            fetching = null;
            RefreshButton.Content = "刷新关注列表";
            RefreshList();
        }
    }

    void QuickSyncCreator(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is string name && !string.IsNullOrWhiteSpace(name))
            _ = RunSyncBatchAsync([name], fullSync: false);
    }

    void FullSyncCreator(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is string name && !string.IsNullOrWhiteSpace(name))
            _ = RunSyncBatchAsync([name], fullSync: true);
    }

    void SyncFilteredCreators(object sender, RoutedEventArgs e)
    {
        if (syncing != null) { syncing.Cancel(); return; }
        var visible = (CreatorList.ItemsSource as IEnumerable<CreatorRow>)?.Select(r => r.Username).ToArray() ?? [];
        if (visible.Length == 0) { Status.Text = "当前列表没有可追更的画师。"; return; }
        _ = RunSyncBatchAsync(visible, fullSync: false);
    }

    async Task RunSyncBatchAsync(string[] targetCreators, bool fullSync)
    {
        if (syncing != null) { Status.Text = "正在同步中，请先停止当前任务或稍候。"; return; }
        if (string.IsNullOrWhiteSpace(options.DataFolder))
        {
            SettingsTab.IsChecked = true;
            Status.Text = "请先设置本地图库目录。";
            return;
        }
        var activeDb = EnsureDb();
        if (activeDb == null) { Status.Text = "无法打开本地数据库 flybox.db。"; return; }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        syncing = cts;
        BatchSyncButton.Content = "停止同步";
        SyncBar.Visibility = Visibility.Visible;
        SyncBar.IsIndeterminate = true;

        int totalNew = 0, totalDl = 0, totalFail = 0, doneCreators = 0;
        var engine = new CivitaiSync(activeDb, options.DataFolder, app.Settings.Media);
        var progress = new Progress<SyncProgress>(p =>
        {
            SyncBar.IsIndeterminate = p.Percent <= 0;
            SyncBar.Value = p.Percent;
            Status.Text = targetCreators.Length > 1
                ? $"({doneCreators + 1}/{targetCreators.Length}) {p.Text}"
                : p.Text;
        });

        try
        {
            foreach (var creator in targetCreators)
            {
                cts.Token.ThrowIfCancellationRequested();
                var (added, dl, fail) = await engine.SyncCreatorAsync(creator, options.ApiKey, fullSync, progress, cts.Token);
                totalNew += added;
                totalDl += dl;
                totalFail += fail;
                doneCreators++;
                dbSummaries = await Task.Run(activeDb.GetCreatorSummaries);
                UpdateSidebar();
                RefreshList();
            }
            Status.Text = $"同步完成（{doneCreators} 位画师）：新增记录 {totalNew} 条，下载 {totalDl} 份" + (totalFail > 0 ? $"，失败 {totalFail} 份。" : "。");
        }
        catch (OperationCanceledException)
        {
            Status.Text = $"已停止同步（已完成 {doneCreators} 位，下载 {totalDl} 份）。";
        }
        catch (Exception ex)
        {
            Status.Text = "同步失败：" + ex.Message;
        }
        finally
        {
            syncing = null;
            BatchSyncButton.Content = "⚡ 批量追更";
            SyncBar.Visibility = Visibility.Collapsed;
            dbSummaries = await Task.Run(activeDb.GetCreatorSummaries);
            UpdateSidebar();
            RefreshList();
        }
    }

    async void ReindexDatabase(object sender, RoutedEventArgs e)
    {
        if (syncing != null || fetching != null) { Status.Text = "请先等待当前任务完成。"; return; }
        await ReloadLocalStatsAsync(forceImport: true);
    }

    void ToggleStar(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not string name || string.IsNullOrWhiteSpace(name)) return;
        options.Starred ??= [];
        int idx = options.Starred.FindIndex(s => s.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) options.Starred.RemoveAt(idx);
        else options.Starred.Add(name);
        app.Save();
        RefreshList();
    }

    void OpenProfile(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not string name || string.IsNullOrWhiteSpace(name)) return;
        try
        {
            Process.Start(new ProcessStartInfo($"{CivitaiClient.BaseHost}/user/{Uri.EscapeDataString(name)}") { UseShellExecute = true });
        }
        catch { Status.Text = "无法打开浏览器。"; }
    }

    void OpenCreatorFolder(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not string path || string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            Status.Text = "本地目录不存在。";
            return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { Status.Text = "无法打开本地目录。"; }
    }

    void OpenDataFolder(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(options.DataFolder) || !Directory.Exists(options.DataFolder))
        {
            Status.Text = "图库目录不存在，请在「账号与设置」重新选择。";
            return;
        }
        try { Process.Start(new ProcessStartInfo(options.DataFolder) { UseShellExecute = true }); }
        catch { Status.Text = "无法打开图库目录。"; }
    }

    async void VerifyKey(object sender, RoutedEventArgs e)
    {
        if (verifying) return;
        string key = ApiKeyBox.Text.Trim();
        if (string.IsNullOrEmpty(key)) { Status.Text = "请先输入 API Key。"; return; }
        verifying = true;
        VerifyButton.IsEnabled = false;
        Status.Text = "正在连接 civitai.red 验证 API Key…";
        try
        {
            var client = new CivitaiClient(app.Settings.Media);
            var (ok, username, message) = await client.VerifyKeyAsync(key, lifetime.Token);
            Status.Text = message;
            if (ok)
            {
                options.ApiKey = key;
                options.Username = username;
                UsernameBox.Text = username;
                app.Save();
                SyncSettingsFields();
            }
        }
        finally
        {
            verifying = false;
            VerifyButton.IsEnabled = true;
        }
    }

    void SaveAccount(object sender, RoutedEventArgs e)
    {
        options.ApiKey = ApiKeyBox.Text.Trim();
        options.Username = UsernameBox.Text.Trim();
        app.Save();
        SyncSettingsFields();
        Status.Text = "账号配置已保存。";
    }

    void ChooseDataFolder(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择 Civitai 本地图库目录" };
        if (picker.ShowDialog(this) != true) return;
        options.DataFolder = picker.FolderName;
        app.Save();
        SyncSettingsFields();
        Status.Text = "已更新本地图库目录，正在扫描本地统计…";
        _ = ReloadLocalStatsAsync();
    }

    void ImportLegacyIni(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 CivitaiSyncTool 的 config.ini",
            Filter = "配置文件 (*.ini)|*.ini|所有文件 (*.*)|*.*"
        };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            var res = CivitaiLibrary.ReadLegacyIni(picker.FileName);
            Status.Text = res.Message;
            if (!res.Ok) return;
            if (!string.IsNullOrWhiteSpace(res.Username)) options.Username = res.Username;
            if (!string.IsNullOrWhiteSpace(res.ApiKey)) options.ApiKey = res.ApiKey;
            if (!string.IsNullOrWhiteSpace(res.DataFolder)) options.DataFolder = res.DataFolder;
            app.Save();
            SyncSettingsFields();
            _ = ReloadLocalStatsAsync();
        }
        catch { Status.Text = "读取配置文件失败。"; }
    }
}
