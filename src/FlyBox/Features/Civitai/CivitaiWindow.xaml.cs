using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FlyBox;

public partial class CivitaiWindow : Window
{
    const int MaxPreviewsPerCreator = 6;

    sealed class PreviewThumb
    {
        public required ImageSource Image { get; init; }
        public required string OpenTarget { get; init; }
        public required string Tooltip { get; init; }
    }

    sealed class CreatorRow : INotifyPropertyChanged
    {
        static readonly Brush GoldBrush = CreateFrozenBrush(Color.FromRgb(250, 173, 20));
        static Brush Muted => (Brush)Application.Current.FindResource("MutedBrush");
        static Brush CreateFrozenBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        public required string Username { get; init; }
        public required string Detail { get; init; }
        public required int Rating { get; init; }
        public required int FileCount { get; init; }
        public required int NewCount { get; init; }
        public required bool HasMoreNew { get; init; }
        public required bool CompactMode { get; init; }
        public required string LocalFolder { get; init; }
        public required List<string> LocalPreviewPaths { get; init; }
        public ObservableCollection<PreviewThumb> Previews { get; } = [];
        public string Star1Glyph => Rating >= 1 ? "★" : "☆";
        public string Star2Glyph => Rating >= 2 ? "★" : "☆";
        public string Star3Glyph => Rating >= 3 ? "★" : "☆";
        public string Star4Glyph => Rating >= 4 ? "★" : "☆";
        public string Star5Glyph => Rating >= 5 ? "★" : "☆";
        public Brush Star1Brush => Rating >= 1 ? GoldBrush : Muted;
        public Brush Star2Brush => Rating >= 2 ? GoldBrush : Muted;
        public Brush Star3Brush => Rating >= 3 ? GoldBrush : Muted;
        public Brush Star4Brush => Rating >= 4 ? GoldBrush : Muted;
        public Brush Star5Brush => Rating >= 5 ? GoldBrush : Muted;
        public string UpdateBadgeText => NewCount > 0 ? (HasMoreNew ? $"+{NewCount}+ 新" : $"+{NewCount} 新") : "";
        public Visibility UpdateBadgeVisibility => NewCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FolderVisibility => string.IsNullOrEmpty(LocalFolder) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility PreviewVisibility => !CompactMode ? Visibility.Visible : Visibility.Collapsed;

        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetPreviews(IEnumerable<PreviewThumb> items)
        {
            Previews.Clear();
            foreach (var item in items) Previews.Add(item);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewVisibility)));
        }
    }

    readonly App app;
    readonly CivitaiOptions options;
    readonly CancellationTokenSource lifetime = new();
    readonly ConcurrentDictionary<string, List<PreviewThumb>> previewCache = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, byte> previewInFlight = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, (int Count, bool HasMore)> pendingUpdates = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim onlinePreviewGate = new(3, 3);
    List<CivitaiCreator> creators = [];
    Dictionary<string, DbCreatorSummary> dbSummaries = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, List<string>> dbPreviews = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string, int> creatorRatings = new(StringComparer.OrdinalIgnoreCase);
    HttpClient? previewHttp;
    CivitaiDb? db;
    CancellationTokenSource? fetching;
    CancellationTokenSource? syncing;
    CancellationTokenSource? probing;
    bool verifying;
    bool unfollowing;
    bool syncingUi;
    bool reloading;

    internal bool Busy => fetching != null || syncing != null || probing != null || verifying;

    internal CivitaiWindow(App owner)
    {
        app = owner;
        options = app.Settings.Civitai;
        syncingUi = true;
        InitializeComponent();
        syncingUi = false;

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
        RefreshList();
        Closing += (_, e) => { if (!lifetime.IsCancellationRequested) { e.Cancel = true; Hide(); } };
        if (app.CivitaiAutoSync != null)
            app.CivitaiAutoSync.Completed += OnAutoSyncCompleted;
    }

    void OnAutoSyncCompleted(AutoSyncSummary summary) => Dispatcher.InvokeAsync(() =>
    {
        if (lifetime.IsCancellationRequested) return;
        SyncAutoSyncControls();
        if (summary.Downloaded > 0 || summary.Added > 0)
        {
            previewCache.Clear();
            _ = ReloadLocalStatsAsync();
        }
        Status.Text = summary.Creators == 0
            ? $"后台自动追更：暂无符合条件的 {Math.Clamp(options.AutoSyncMinRating, 1, 5)} 星画师。"
            : $"后台自动追更完成（{summary.Creators} 位）：新增 {summary.Added} 条，下载 {summary.Downloaded} 份" +
              (summary.Skipped > 0 ? $"，底模过滤跳过 {summary.Skipped} 份。" : "。");
    });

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
        if (app.CivitaiAutoSync != null)
            app.CivitaiAutoSync.Completed -= OnAutoSyncCompleted;
        lifetime.Cancel();
        fetching?.Cancel();
        syncing?.Cancel();
        probing?.Cancel();
        previewHttp?.Dispose();
        previewHttp = null;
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
        SyncBaseModelBox();
        SyncAutoSyncControls();
        UpdateSidebar();
    }

    void SyncAutoSyncControls()
    {
        if (AutoSyncToggle == null || AutoSyncRatingBox == null || AutoSyncIntervalBox == null) return;
        syncingUi = true;
        try
        {
            AutoSyncToggle.IsChecked = options.AutoSyncEnabled;
            SelectComboByTag(AutoSyncRatingBox, Math.Clamp(options.AutoSyncMinRating, 1, 5).ToString(), 0);
            SelectComboByTag(AutoSyncIntervalBox, Math.Clamp(options.AutoSyncIntervalMinutes, 60, 1440).ToString(), 1);
            if (AutoSyncStatusLabel != null)
            {
                string last = string.IsNullOrWhiteSpace(options.LastAutoSyncAt) ? "尚未执行过后台追更" : $"上次后台追更：{options.LastAutoSyncAt}";
                AutoSyncStatusLabel.Text = $"{last}   ·   FlyBox 常驻后台时会自动按间隔静默追更。";
            }
        }
        finally { syncingUi = false; }
    }

    static void SelectComboByTag(ComboBox box, string tag, int fallbackIndex)
    {
        int found = fallbackIndex;
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                found = i;
                break;
            }
        }
        box.SelectedIndex = found;
    }

    void AutoSyncSettingChanged(object sender, RoutedEventArgs e)
    {
        if (syncingUi || AutoSyncToggle == null || AutoSyncRatingBox == null || AutoSyncIntervalBox == null) return;
        options.AutoSyncEnabled = AutoSyncToggle.IsChecked == true;
        if (AutoSyncRatingBox.SelectedItem is ComboBoxItem rItem && int.TryParse(rItem.Tag?.ToString(), out int minRating))
            options.AutoSyncMinRating = minRating;
        if (AutoSyncIntervalBox.SelectedItem is ComboBoxItem iItem && int.TryParse(iItem.Tag?.ToString(), out int interval))
            options.AutoSyncIntervalMinutes = interval;
        app.Save();
        Status.Text = options.AutoSyncEnabled
            ? $"已启用后台自动追更：{options.AutoSyncMinRating} 星及以上画师，每 {options.AutoSyncIntervalMinutes / 60} 小时检查一次。"
            : "已关闭高星画师后台自动追更。";
    }

    async void RunAutoSyncNow(object sender, RoutedEventArgs e)
    {
        var svc = app.CivitaiAutoSync;
        if (svc == null) return;
        if (svc.Running || Busy) { Status.Text = "当前已有同步任务正在运行，请稍候。"; return; }
        RunAutoSyncNowButton.IsEnabled = false;
        Status.Text = $"正在后台追更 {Math.Clamp(options.AutoSyncMinRating, 1, 5)} 星及以上画师…";
        try
        {
            await svc.RunOnceAsync(manual: true, lifetime.Token);
        }
        finally
        {
            RunAutoSyncNowButton.IsEnabled = true;
        }
    }

    void SyncBaseModelBox()
    {
        if (BaseModelBox == null) return;
        syncingUi = true;
        try
        {
            string target = options.BaseModelFilter ?? "";
            int found = 0;
            for (int i = 0; i < BaseModelBox.Items.Count; i++)
            {
                if (BaseModelBox.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag?.ToString() ?? "", target, StringComparison.OrdinalIgnoreCase))
                {
                    found = i;
                    break;
                }
            }
            BaseModelBox.SelectedIndex = found;
        }
        finally { syncingUi = false; }
    }

    void BaseModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingUi || BaseModelBox?.SelectedItem is not ComboBoxItem item) return;
        string filter = item.Tag?.ToString() ?? "";
        options.BaseModelFilter = filter;
        app.Save();
        Status.Text = string.IsNullOrEmpty(filter)
            ? "底模过滤已关闭：下载全部底模作品。"
            : $"底模过滤已设为「{item.Content}」：同步时仅下载匹配的底模作品。";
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
        if (reloading && !forceImport) return;
        string folder = options.DataFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            dbSummaries = new(StringComparer.OrdinalIgnoreCase);
            dbPreviews = new(StringComparer.OrdinalIgnoreCase);
            UpdateSidebar();
            RefreshList();
            return;
        }
        reloading = true;
        try
        {
            var activeDb = await Task.Run(EnsureDb);
            if (lifetime.IsCancellationRequested) return;
            if (activeDb == null)
            {
                RefreshList();
                return;
            }

            bool needImport = forceImport || await Task.Run(activeDb.IsEmpty);
            if (needImport)
                Status.Text = "正在初始化 flybox.db 并导入现有图库索引…";

            var result = await Task.Run(() =>
            {
                (int Creators, int Records, int Files)? imported = null;
                if (needImport) imported = activeDb.ImportLegacyFolder();
                var ratings = activeDb.GetCreatorRatings();
                // 一次性把旧版 preferences.json 里的特别关注迁移为 5 星写入 flybox.db
                if (ratings.Count == 0 && options.Starred is { Count: > 0 })
                {
                    foreach (var s in options.Starred)
                    {
                        if (string.IsNullOrWhiteSpace(s)) continue;
                        activeDb.SetCreatorRating(s, 5);
                        ratings[s] = 5;
                    }
                }
                return (imported, activeDb.GetCreatorSummaries(), activeDb.GetCreatorPreviewPaths(MaxPreviewsPerCreator), ratings);
            });
            if (lifetime.IsCancellationRequested) return;
            dbSummaries = result.Item2;
            dbPreviews = result.Item3;
            creatorRatings = result.Item4;
            if (result.imported is { } imp && (imp.Records > 0 || forceImport))
                Status.Text = $"flybox.db 索引就绪：导入 {imp.Creators} 位画师、{imp.Records} 条记录、{imp.Files} 份本地媒体。";
            UpdateSidebar();
            RefreshList();
        }
        finally
        {
            reloading = false;
        }
    }

    void RefreshList()
    {
        if (CreatorList == null) return;
        string query = SearchBox?.Text?.Trim() ?? "";
        int starFilter = FilterBox?.SelectedIndex ?? 0;
        int statusFilter = StatusFilterBox?.SelectedIndex ?? 0;
        int sortMode = SortBox?.SelectedIndex ?? 0;
        bool compact = CompactToggle?.IsChecked == true;

        var rows = creators.Select(c =>
        {
            dbSummaries.TryGetValue(c.Username, out var st);
            int files = st?.FileCount ?? 0;
            int total = st?.TotalCount ?? 0;
            int ignored = st?.IgnoredCount ?? 0;
            creatorRatings.TryGetValue(c.Username, out int rating);
            pendingUpdates.TryGetValue(c.Username, out var upd);
            string detail = files > 0
                ? $"本地 {files} 份" + (total > 0 ? $"   ·   记录 {total}" : "") + (ignored > 0 ? $"   ·   忽略 {ignored}" : "")
                : (total > 0 ? $"本地 0 份   ·   记录 {total}" : "本地尚未下载");
            if (!string.IsNullOrWhiteSpace(st?.LastSyncAt)) detail += $"   ·   更新 {st.LastSyncAt}";
            string creatorDir = files > 0 && !string.IsNullOrWhiteSpace(options.DataFolder)
                ? Path.Combine(options.DataFolder, c.Username)
                : "";
            dbPreviews.TryGetValue(c.Username, out var localPaths);
            var row = new CreatorRow
            {
                Username = c.Username,
                Detail = detail,
                Rating = rating,
                FileCount = files,
                NewCount = upd.Count,
                HasMoreNew = upd.HasMore,
                CompactMode = compact,
                LocalFolder = creatorDir,
                LocalPreviewPaths = localPaths ?? []
            };
            if (!compact && previewCache.TryGetValue(c.Username, out var cached) && cached.Count > 0)
                row.SetPreviews(cached);
            return row;
        });

        if (query.Length > 0)
            rows = rows.Where(r => r.Username.Contains(query, StringComparison.OrdinalIgnoreCase));

        rows = starFilter switch
        {
            1 => rows.Where(r => r.Rating > 0),
            2 => rows.Where(r => r.Rating >= 5),
            3 => rows.Where(r => r.Rating >= 4),
            4 => rows.Where(r => r.Rating >= 3),
            _ => rows
        };

        rows = statusFilter switch
        {
            1 => rows.Where(r => r.NewCount > 0),
            2 => rows.Where(r => r.FileCount > 0),
            3 => rows.Where(r => r.FileCount == 0),
            _ => rows
        };

        var ordered = sortMode switch
        {
            1 => rows.OrderByDescending(r => r.NewCount).ThenByDescending(r => r.Rating).ThenBy(r => r.Username, StringComparer.OrdinalIgnoreCase),
            2 => rows.OrderByDescending(r => r.FileCount).ThenByDescending(r => r.Rating).ThenBy(r => r.Username, StringComparer.OrdinalIgnoreCase),
            3 => rows.OrderBy(r => r.Username, StringComparer.OrdinalIgnoreCase),
            _ => rows.OrderByDescending(r => r.Rating).ThenByDescending(r => r.NewCount > 0).ThenByDescending(r => r.FileCount > 0).ThenBy(r => r.Username, StringComparer.OrdinalIgnoreCase)
        };

        var list = ordered.ToList();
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
        int ratedCreators = creators.Count(c => creatorRatings.TryGetValue(c.Username, out var rv) && rv > 0);
        int updatedCreators = pendingUpdates.Count(kv => kv.Value.Count > 0);
        StatsBadge.Text = creators.Count > 0
            ? $"本地已有图 {downloadedCreators} 位   ·   ★ 已评星 {ratedCreators} 位" + (updatedCreators > 0 ? $"   ·   有更新 {updatedCreators} 位" : "")
            : "";
    }

    void SearchChanged(object sender, TextChangedEventArgs e) => RefreshList();
    void FilterChanged(object sender, SelectionChangedEventArgs e) => RefreshList();
    void CompactModeChanged(object sender, RoutedEventArgs e) => RefreshList();

    string GetPreviewCacheDir(string username)
    {
        string baseDir = !string.IsNullOrWhiteSpace(options.DataFolder) && Directory.Exists(options.DataFolder)
            ? Path.Combine(options.DataFolder, ".preview-cache")
            : Path.Combine(app.Root, "civitai-preview-cache");
        string safe = string.Concat(username.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        return Path.Combine(baseDir, safe);
    }

    List<PreviewThumb> TryLoadDiskPreviewCache(string username)
    {
        string dir = GetPreviewCacheDir(username);
        if (!Directory.Exists(dir)) return [];
        string metaPath = Path.Combine(dir, "meta.txt");
        string[] urls = File.Exists(metaPath) ? File.ReadAllLines(metaPath) : [];
        List<PreviewThumb> list = [];
        for (int i = 0; i < MaxPreviewsPerCreator; i++)
        {
            string imgPath = Path.Combine(dir, $"{i}.img");
            if (!File.Exists(imgPath)) continue;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 200;
                bmp.UriSource = new Uri(imgPath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                string target = i < urls.Length && !string.IsNullOrWhiteSpace(urls[i])
                    ? urls[i]
                    : $"{CivitaiClient.BaseHost}/user/{Uri.EscapeDataString(username)}";
                list.Add(new PreviewThumb
                {
                    Image = bmp,
                    OpenTarget = target,
                    Tooltip = $"{username} · 在线预览缓存（点击查看原图）"
                });
            }
            catch { }
        }
        return list;
    }

    async Task<List<PreviewThumb>> DownloadAndCacheOnlinePreviewsAsync(
        HttpClient http, string username, List<CivitaiPreviewItem> items, CancellationToken ct)
    {
        List<PreviewThumb> thumbs = [];
        List<string> savedUrls = [];
        string dir = GetPreviewCacheDir(username);
        try { Directory.CreateDirectory(dir); } catch { }

        int idx = 0;
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested || thumbs.Count >= MaxPreviewsPerCreator) break;
            try
            {
                var bytes = await http.GetByteArrayAsync(item.ThumbUrl, ct);
                var bmp = DecodeThumbnailBytes(bytes);
                if (bmp != null)
                {
                    try { await File.WriteAllBytesAsync(Path.Combine(dir, $"{idx}.img"), bytes, ct); } catch { }
                    savedUrls.Add(item.FullUrl);
                    thumbs.Add(new PreviewThumb
                    {
                        Image = bmp,
                        OpenTarget = item.FullUrl,
                        Tooltip = $"{username} · 在线预览（点击查看原图）"
                    });
                    idx++;
                }
            }
            catch { }
        }
        if (savedUrls.Count > 0)
        {
            try { await File.WriteAllLinesAsync(Path.Combine(dir, "meta.txt"), savedUrls, ct); } catch { }
        }
        return thumbs;
    }

    void CreatorRowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is CreatorRow row && !row.CompactMode)
            _ = LoadRowPreviewsAsync(fe, row);
    }

    void CreatorRowDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.IsLoaded && e.NewValue is CreatorRow row && !row.CompactMode)
            _ = LoadRowPreviewsAsync(fe, row);
    }

    async Task LoadRowPreviewsAsync(FrameworkElement fe, CreatorRow row)
    {
        if (lifetime.IsCancellationRequested || row.CompactMode) return;
        string username = row.Username;

        if (previewCache.TryGetValue(username, out var cached))
        {
            if (cached.Count > 0 && row.Previews.Count == 0)
                row.SetPreviews(cached);
            return;
        }

        if (!previewInFlight.TryAdd(username, 0)) return;
        try
        {
            if (row.LocalPreviewPaths.Count > 0)
            {
                var paths = row.LocalPreviewPaths.ToArray();
                var thumbs = await Task.Run(() => LoadLocalThumbnails(paths), lifetime.Token);
                previewCache[username] = thumbs;
                if (!lifetime.IsCancellationRequested && thumbs.Count > 0 &&
                    fe.DataContext is CreatorRow curLocal && curLocal.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
                    curLocal.SetPreviews(thumbs);
                return;
            }

            // 先读本地磁盘缓存（.preview-cache），有则零流量秒出
            var diskCached = await Task.Run(() => TryLoadDiskPreviewCache(username), lifetime.Token);
            if (diskCached.Count > 0)
            {
                previewCache[username] = diskCached;
                if (!lifetime.IsCancellationRequested &&
                    fe.DataContext is CreatorRow curDisk && curDisk.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
                    curDisk.SetPreviews(diskCached);
                return;
            }

            // 本地尚未下载且无磁盘缓存：等 150ms 确认仍在可视区内再按限流拉取在线缩略图
            await Task.Delay(150, lifetime.Token);
            if (!fe.IsLoaded || !ReferenceEquals(fe.DataContext, row)) return;

            await onlinePreviewGate.WaitAsync(lifetime.Token);
            try
            {
                if (!fe.IsLoaded || !ReferenceEquals(fe.DataContext, row)) return;
                if (previewCache.TryGetValue(username, out var again))
                {
                    if (again.Count > 0) row.SetPreviews(again);
                    return;
                }

                var client = new CivitaiClient(app.Settings.Media);
                previewHttp ??= client.CreateHttp(options.ApiKey);
                var items = await client.FetchCreatorPreviewUrlsAsync(previewHttp, username, MaxPreviewsPerCreator, lifetime.Token);
                var thumbs = await DownloadAndCacheOnlinePreviewsAsync(previewHttp, username, items, lifetime.Token);
                previewCache[username] = thumbs;
                if (!lifetime.IsCancellationRequested && thumbs.Count > 0 &&
                    fe.DataContext is CreatorRow current && current.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
                    current.SetPreviews(thumbs);
            }
            finally
            {
                onlinePreviewGate.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            previewInFlight.TryRemove(username, out _);
        }
    }

    static List<PreviewThumb> LoadLocalThumbnails(string[] paths)
    {
        List<PreviewThumb> list = [];
        foreach (var path in paths)
        {
            try
            {
                if (!File.Exists(path)) continue;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 200;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                list.Add(new PreviewThumb
                {
                    Image = bmp,
                    OpenTarget = path,
                    Tooltip = $"本地图片：{Path.GetFileName(path)}（点击打开）"
                });
            }
            catch { }
        }
        return list;
    }

    static BitmapImage? DecodeThumbnailBytes(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 200;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    void PreviewThumbClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is PreviewThumb thumb && !string.IsNullOrWhiteSpace(thumb.OpenTarget))
        {
            e.Handled = true;
            try { Process.Start(new ProcessStartInfo(thumb.OpenTarget) { UseShellExecute = true }); }
            catch { Status.Text = "无法打开预览图片。"; }
        }
    }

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

    async void ProbeUpdates(object sender, RoutedEventArgs e)
    {
        if (probing != null) { probing.Cancel(); return; }
        if (syncing != null || fetching != null) { Status.Text = "请先等待当前任务完成。"; return; }
        var visible = (CreatorList.ItemsSource as IEnumerable<CreatorRow>)?.Select(r => r.Username).ToArray() ?? [];
        if (visible.Length == 0) { Status.Text = "当前筛选列表没有可检查的画师。"; return; }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        probing = cts;
        ProbeButton.Content = "停止检查";
        SyncBar.Visibility = Visibility.Visible;
        SyncBar.IsIndeterminate = false;
        SyncBar.Value = 0;

        var activeDb = EnsureDb();
        var client = new CivitaiClient(app.Settings.Media);
        using var http = client.CreateHttp(options.ApiKey);
        int done = 0, updated = 0, totalNew = 0;

        try
        {
            foreach (var creator in visible)
            {
                cts.Token.ThrowIfCancellationRequested();
                Status.Text = $"正在检查更新（{done + 1}/{visible.Length}）：{creator}…";
                try
                {
                    var known = activeDb != null
                        ? await Task.Run(() => activeDb.GetCreatorKnownIds(creator), cts.Token)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var (newCount, hasMore, previews) = await client.ProbeCreatorUpdatesAsync(http, creator, known, MaxPreviewsPerCreator, cts.Token);
                    if (newCount > 0)
                    {
                        pendingUpdates[creator] = (newCount, hasMore);
                        updated++;
                        totalNew += newCount;
                    }
                    else
                    {
                        pendingUpdates.TryRemove(creator, out _);
                    }

                    // 顺手刷新尚未本地下载画师的在线预览缓存
                    if ((!dbPreviews.TryGetValue(creator, out var lp) || lp.Count == 0) && previews.Count > 0)
                    {
                        var thumbs = await DownloadAndCacheOnlinePreviewsAsync(http, creator, previews, cts.Token);
                        if (thumbs.Count > 0) previewCache[creator] = thumbs;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }

                done++;
                SyncBar.Value = done * 100.0 / visible.Length;
                if (done % 5 == 0 || done == visible.Length) RefreshList();
                if (done < visible.Length) await Task.Delay(220, cts.Token);
            }
            Status.Text = updated > 0
                ? $"检查完成（共 {done} 位）：发现 {updated} 位画师有新作品（至少 {totalNew} 份）。"
                : $"检查完成（共 {done} 位）：全部已是最新。";
        }
        catch (OperationCanceledException)
        {
            Status.Text = $"已停止检查（已完成 {done}/{visible.Length}，发现 {updated} 位有更新）。";
        }
        finally
        {
            probing = null;
            ProbeButton.Content = "🔍 检查更新";
            SyncBar.Visibility = Visibility.Collapsed;
            RefreshList();
        }
    }

    void OpenCreatorMoreMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string name || string.IsNullOrWhiteSpace(name)) return;
        var menu = new ContextMenu();
        var fullItem = new MenuItem { Header = "全量同步（补齐历史作品）" };
        fullItem.Click += (_, _) => _ = RunSyncBatchAsync([name], fullSync: true);
        var unfollowItem = new MenuItem { Header = "取消关注该画师…" };
        unfollowItem.Click += (_, _) => _ = UnfollowCreatorByNameAsync(name);
        menu.Items.Add(fullItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(unfollowItem);
        menu.PlacementTarget = btn;
        menu.IsOpen = true;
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

        int totalNew = 0, totalDl = 0, totalFail = 0, totalSkipped = 0, doneCreators = 0;
        string baseModelFilter = options.BaseModelFilter ?? "";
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
                var (added, dl, fail, skipped) = await engine.SyncCreatorAsync(creator, options.ApiKey, fullSync, baseModelFilter, progress, cts.Token);
                totalNew += added;
                totalDl += dl;
                totalFail += fail;
                totalSkipped += skipped;
                doneCreators++;
                pendingUpdates.TryRemove(creator, out _);
                previewCache.TryRemove(creator, out _);
                (dbSummaries, dbPreviews) = await Task.Run(() => (activeDb.GetCreatorSummaries(), activeDb.GetCreatorPreviewPaths(MaxPreviewsPerCreator)));
                UpdateSidebar();
                RefreshList();
            }
            Status.Text = $"同步完成（{doneCreators} 位画师）：新增记录 {totalNew} 条，下载 {totalDl} 份" +
                (totalSkipped > 0 ? $"，底模过滤跳过 {totalSkipped} 份" : "") +
                (totalFail > 0 ? $"，失败 {totalFail} 份。" : "。");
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
            (dbSummaries, dbPreviews) = await Task.Run(() => (activeDb.GetCreatorSummaries(), activeDb.GetCreatorPreviewPaths(MaxPreviewsPerCreator)));
            UpdateSidebar();
            RefreshList();
        }
    }

    async void ReindexDatabase(object sender, RoutedEventArgs e)
    {
        if (syncing != null || fetching != null) { Status.Text = "请先等待当前任务完成。"; return; }
        await ReloadLocalStatsAsync(forceImport: true);
    }

    void RateCreator(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.DataContext is not CreatorRow row) return;
        if (!int.TryParse(btn.Tag?.ToString(), out int clicked) || clicked is < 1 or > 5) return;
        int next = row.Rating == clicked ? 0 : clicked;
        if (next > 0) creatorRatings[row.Username] = next;
        else creatorRatings.Remove(row.Username);

        EnsureDb()?.SetCreatorRating(row.Username, next);

        // 同步维护旧 Starred 字段以防尚未配置图库目录时丢失
        options.Starred ??= [];
        int idx = options.Starred.FindIndex(s => s.Equals(row.Username, StringComparison.OrdinalIgnoreCase));
        if (next > 0 && idx < 0) options.Starred.Add(row.Username);
        else if (next == 0 && idx >= 0) options.Starred.RemoveAt(idx);
        app.Save();

        Status.Text = next > 0 ? $"已将 {row.Username} 设为 {next} 星。" : $"已清除 {row.Username} 的星级。";
        RefreshList();
    }

    async void UnfollowCreator(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is string name && !string.IsNullOrWhiteSpace(name))
            await UnfollowCreatorByNameAsync(name);
    }

    async Task UnfollowCreatorByNameAsync(string name)
    {
        if (unfollowing) return;
        var target = creators.FirstOrDefault(c => c.Username.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (target == null) return;
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            SettingsTab.IsChecked = true;
            Status.Text = "取关需要有效的 API Key，请先在「账号与设置」配置。";
            return;
        }

        string creatorDir = string.IsNullOrWhiteSpace(options.DataFolder) ? "" : Path.Combine(options.DataFolder, target.Username);
        bool hasLocalDir = !string.IsNullOrEmpty(creatorDir) && Directory.Exists(creatorDir);
        var (confirmed, recycleLocal) = ConfirmUnfollow(target.Username, hasLocalDir);
        if (!confirmed) return;

        unfollowing = true;
        Status.Text = $"正在从 civitai.red 取消关注 {target.Username}…";
        try
        {
            var client = new CivitaiClient(app.Settings.Media);
            var (ok, message) = await client.UnfollowCreatorAsync(target.Id, options.ApiKey, lifetime.Token);
            if (!ok)
            {
                Status.Text = $"取关 {target.Username} 失败：{message}";
                return;
            }

            creators.RemoveAll(c => c.Username.Equals(target.Username, StringComparison.OrdinalIgnoreCase));
            CivitaiLibrary.SaveCache(app.Root, creators);
            EnsureDb()?.MarkUnfollowed(target.Username);
            previewCache.TryRemove(target.Username, out _);

            string extra = "";
            if (recycleLocal && hasLocalDir)
            {
                try
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(
                        creatorDir,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    dbSummaries.Remove(target.Username);
                    dbPreviews.Remove(target.Username);
                    extra = "（本地目录已移入回收站）";
                }
                catch { extra = "（本地目录移入回收站失败，请手动清理）"; }
            }

            UpdateSidebar();
            RefreshList();
            Status.Text = $"已取关 {target.Username}{extra}。";
        }
        catch (OperationCanceledException) { }
        finally { unfollowing = false; }
    }

    (bool Confirmed, bool RecycleLocal) ConfirmUnfollow(string username, bool hasLocalDir)
    {
        bool confirmed = false;
        var dlg = new Window
        {
            Owner = this,
            Title = "确认取关",
            Width = 390,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("CanvasBrush"),
            Foreground = (Brush)FindResource("InkBrush"),
            FontFamily = FontFamily,
            FontSize = 13
        };
        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = $"确定要在 civitai.red 上取消关注「{username}」吗？",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(new TextBlock
        {
            Text = "取消关注后会从当前关注列表移除，默认保留本地已下载的图片。",
            Foreground = (Brush)FindResource("MutedBrush"),
            Margin = new Thickness(0, 8, 0, 12),
            TextWrapping = TextWrapping.Wrap
        });
        var check = new CheckBox
        {
            Content = "同时将该画师的本地文件夹移入回收站",
            Foreground = (Brush)FindResource("InkBrush"),
            Margin = new Thickness(0, 0, 0, 14),
            Visibility = hasLocalDir ? Visibility.Visible : Visibility.Collapsed
        };
        root.Children.Add(check);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "取消", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var okBtn = new Button { Content = "确认取关", Padding = new Thickness(14, 6, 14, 6), Style = (Style)FindResource("Main"), IsDefault = true };
        cancelBtn.Click += (_, _) => dlg.Close();
        okBtn.Click += (_, _) => { confirmed = true; dlg.Close(); };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(okBtn);
        root.Children.Add(buttons);
        dlg.Content = root;
        dlg.ShowDialog();
        return (confirmed, check.IsChecked == true);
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
        previewHttp?.Dispose();
        previewHttp = null;
        app.Save();
        SyncSettingsFields();
        Status.Text = "账号配置已保存。";
    }

    void ChooseDataFolder(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择 Civitai 本地图库目录" };
        if (picker.ShowDialog(this) != true) return;
        options.DataFolder = picker.FolderName;
        previewCache.Clear();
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
