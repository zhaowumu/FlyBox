using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace FlyBox;

public partial class CutoutWindow : Window
{
    readonly App app;
    readonly CutoutEngine engine;
    readonly GpuInfo gpu;
    readonly CancellationTokenSource lifetime = new();
    readonly System.Windows.Threading.DispatcherTimer idleUnloadTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    Bitmap? sourceBitmap;
    Bitmap? resultBitmap;
    string? sourceFileName;
    string? videoInputPath;
    string? videoOutputPath;
    bool showingOriginal;
    bool busy;
    double workZoom = 1.0;
    double workPanX;
    double workPanY;
    bool panningWork;
    System.Windows.Point workPanStart;
    double workPanOriginX;
    double workPanOriginY;
    string modelFilterTag = "";
    CancellationTokenSource? currentOp;

    internal bool Busy => busy;

    internal CutoutWindow(App owner)
    {
        app = owner;
        engine = new CutoutEngine(app.Root, app.Settings);
        gpu = CutoutEngine.DetectGpu();
        InitializeComponent();
        int defaultIdx = engine.DetectCuda().Ready ? 0 : 1; // CUDA 就绪默认 BEN3，纯 DirectML 默认 BEN2
        ModelPicker.ItemsSource = CutoutEngine.ImageModels.Select(m => CutoutEngine.ChoiceLabel(m, gpu)).ToList();
        ModelPicker.SelectedIndex = defaultIdx;
        VideoModelPicker.ItemsSource = CutoutEngine.VideoModels.Select(m => CutoutEngine.ChoiceLabel(m, gpu)).ToList();
        VideoModelPicker.SelectedIndex = defaultIdx;
        SpriteModelPicker.ItemsSource = CutoutEngine.VideoModels.Select(m => CutoutEngine.ChoiceLabel(m, gpu)).ToList();
        SpriteModelPicker.SelectedIndex = defaultIdx;
        UpscaleModelPicker.ItemsSource = CutoutEngine.UpscaleModels.Select(m => $"{m.Name}（{m.SizeHint}）").ToList();
        UpscaleModelPicker.SelectedIndex = 0;
        InitSpriteStudio();
        InitUpscaleStudio();
        WorkTab.IsChecked = true;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && WorkTab.IsChecked == true)
            {
                e.Handled = true;
                PasteImage(this, e);
            }
            else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && UpscaleTab.IsChecked == true)
            {
                e.Handled = true;
                UpscalePasteImage(this, e);
            }
            else if (SpriteTab.IsChecked == true && Keyboard.FocusedElement is not TextBox)
            {
                if (e.Key == Key.Space) { e.Handled = true; SpriteTogglePlay(this, e); }
                else if (e.Key == Key.Left) { e.Handled = true; SpritePrevFrame(this, e); }
                else if (e.Key == Key.Right) { e.Handled = true; SpriteNextFrame(this, e); }
                else if (e.Key == Key.OemOpenBrackets) { e.Handled = true; SpriteSetInPoint(this, e); }
                else if (e.Key == Key.OemCloseBrackets) { e.Handled = true; SpriteSetOutPoint(this, e); }
            }
        };
        idleUnloadTimer.Tick += (_, _) =>
        {
            idleUnloadTimer.Stop();
            if (!IsVisible && !busy && engine.HasLoadedSession)
            {
                engine.Unload();
                RefreshModelCards();
            }
        };
        Closing += (_, e) =>
        {
            if (!lifetime.IsCancellationRequested)
            {
                e.Cancel = true;
                StopSpritePlayback();
                Hide();
                if (!busy && engine.HasLoadedSession) idleUnloadTimer.Start();
            }
        };
        RefreshModelCards();
    }

    internal void Reveal()
    {
        idleUnloadTimer.Stop();
        RefreshModelCards();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Desktop.SetForegroundWindow(this.Handle());
    }

    internal void Terminate()
    {
        idleUnloadTimer.Stop();
        StopSpritePlayback();
        ClearSourcePreview();
        ClearSpriteFrames();
        DisposeUpscaleBitmaps();
        lifetime.Cancel();
        currentOp?.Cancel();
        engine.Dispose();
        sourceBitmap?.Dispose();
        resultBitmap?.Dispose();
    }

    CutoutModelSpec SelectedModel =>
        CutoutEngine.ImageModels[Math.Clamp(ModelPicker.SelectedIndex, 0, CutoutEngine.ImageModels.Length - 1)];
    CutoutModelSpec SelectedVideoModel =>
        CutoutEngine.VideoModels[Math.Clamp(VideoModelPicker.SelectedIndex, 0, CutoutEngine.VideoModels.Length - 1)];
    CutoutModelSpec SelectedSpriteModel =>
        CutoutEngine.VideoModels[Math.Clamp(SpriteModelPicker.SelectedIndex, 0, CutoutEngine.VideoModels.Length - 1)];

    void Navigate(object sender, RoutedEventArgs e)
    {
        if (ModelsPage == null) return;
        WorkPage.Visibility = sender == WorkTab ? Visibility.Visible : Visibility.Collapsed;
        UpscalePage.Visibility = sender == UpscaleTab ? Visibility.Visible : Visibility.Collapsed;
        VideoPage.Visibility = sender == VideoTab ? Visibility.Visible : Visibility.Collapsed;
        SpritePage.Visibility = sender == SpriteTab ? Visibility.Visible : Visibility.Collapsed;
        ModelsPage.Visibility = sender == ModelsTab ? Visibility.Visible : Visibility.Collapsed;
        EnvPage.Visibility = sender == EnvTab ? Visibility.Visible : Visibility.Collapsed;
        Heading.Text = sender == WorkTab ? "图片抠图"
            : sender == UpscaleTab ? "高清超分"
            : sender == VideoTab ? "视频抠图"
            : sender == SpriteTab ? "2D 序列帧工坊"
            : sender == ModelsTab ? "模型管理"
            : "运行环境";
        if (sender != SpriteTab) StopSpritePlayback();
        if (sender == ModelsTab || sender == EnvTab) RefreshModelCards();
        if (sender == SpriteTab) RefreshSpriteVisuals();
        if (sender == UpscaleTab) RefreshUpscaleVisuals();
    }

    void PickModelFilter(object sender, RoutedEventArgs e)
    {
        if (sender is Button b)
        {
            modelFilterTag = b.Tag?.ToString() ?? "";
            RefreshModelCards();
        }
    }

    void UpdateModelFilterButtons()
    {
        if (FilterTagAll == null) return;
        var activeBg = (System.Windows.Media.Brush)FindResource("PrimaryBrush");
        var normalBg = (System.Windows.Media.Brush)FindResource("SoftBrush");
        var activeFg = System.Windows.Media.Brushes.White;
        var normalFg = (System.Windows.Media.Brush)FindResource("SecondaryBrush");
        foreach (var b in new[] { FilterTagAll, FilterTagImage, FilterTagVideo, FilterTagSprite, FilterTagUpscale, FilterTagHair, FilterTagReady })
        {
            bool on = string.Equals(b.Tag?.ToString() ?? "", modelFilterTag, StringComparison.Ordinal);
            b.Background = on ? activeBg : normalBg;
            b.Foreground = on ? activeFg : normalFg;
        }
    }

    void WorkBgChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WorkPreviewBg == null) return;
        WorkPreviewBg.Background = PickPreviewBrush(WorkBgPicker.SelectedIndex);
    }

    System.Windows.Media.Brush PickPreviewBrush(int index) => index switch
    {
        1 => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 20, 24)),
        2 => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 245, 245)),
        3 => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 177, 64)),
        _ => (System.Windows.Media.Brush)FindResource("CheckerBrush")
    };

    void ModelChanged(object sender, SelectionChangedEventArgs e) => UpdateRunButtonLabel();
    void VideoModelChanged(object sender, SelectionChangedEventArgs e) => UpdateRunButtonLabel();

    void UpdateRunButtonLabel()
    {
        if (RunBtn == null || RunVideoBtn == null) return;
        if (busy) return;
        var model = SelectedModel;
        RunBtn.Content = engine.IsDownloaded(model) ? "✂️ 开始抠图" : $"下载并抠图 ({model.SizeHint})";
        var vModel = SelectedVideoModel;
        RunVideoBtn.Content = engine.IsDownloaded(vModel) ? "🎬 开始视频抠图" : $"下载并抠图 ({vModel.SizeHint})";
        UpdateUpscaleRunLabel();
    }

    void ToggleCpuMode(object sender, RoutedEventArgs e)
    {
        if (busy) { UseCpuCheck.IsChecked = engine.ForceCpu; return; }
        engine.ForceCpu = UseCpuCheck.IsChecked == true;
        RefreshModelCards();
        Status.Text = engine.ForceCpu
            ? "已切换为仅 CPU 模式（已限制最多使用一半核心，防止整机卡死）。"
            : "已切换为优先 GPU（DirectML）加速模式。";
    }

    void ReleaseVram(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        engine.Unload();
        RefreshModelCards();
        Status.Text = "已卸载模型并释放显存。";
    }

    void UpdateSideInfo()
    {
        int ready = CutoutEngine.Models.Count(engine.IsDownloaded);
        var cuda = engine.DetectCuda();
        string gpuLine = gpu.HasGpu ? $"{gpu.ShortName} · {gpu.VramGb:0.#}G" : "未检测到独显";
        string modeLine = engine.ForceCpu
            ? "CPU (限半核)"
            : cuda.Ready
                ? (engine.NeedsRestartForCuda ? "DirectML (重启切 CUDA)" : "优先 CUDA")
                : "优先 DirectML";
        SideInfo.Text = $"显卡   {gpuLine}\n模型   {ready} / {CutoutEngine.Models.Length} 已就绪\n模式   {modeLine}\n显存   {engine.LoadedSummary}";
        if (ReleaseVramBtn != null) ReleaseVramBtn.IsEnabled = !busy && engine.HasLoadedSession;
        if (InstallCudaSideBtn != null)
        {
            InstallCudaSideBtn.Visibility = cuda.IsNvidiaGpu && !cuda.Ready ? Visibility.Visible : Visibility.Collapsed;
            InstallCudaSideBtn.IsEnabled = !busy;
        }
    }

    void RefreshModelCards()
    {
        UpdateSideInfo();
        UpdateRunButtonLabel();

        EnvCardHost.Children.Clear();
        BuildCudaEnvCard();
        UpdateModelFilterButtons();

        ModelCards.Children.Clear();
        foreach (var model in CutoutEngine.Models)
        {
            var m = model;
            bool installed = engine.IsDownloaded(m);
            if (modelFilterTag == "__ready__" && !installed) continue;
            if (!string.IsNullOrEmpty(modelFilterTag) && modelFilterTag != "__ready__" && !m.Tags.Contains(modelFilterTag)) continue;

            var card = new Border { Style = (Style)FindResource("Sheet"), Padding = new Thickness(20, 16, 20, 16), Margin = new Thickness(0, 0, 0, 12) };
            var dock = new DockPanel();

            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
            if (!installed)
            {
                var dl = new Button { Content = $"下载 ({m.SizeHint})", Style = (Style)FindResource("Main"), IsEnabled = !busy };
                dl.Click += async (_, _) => await DownloadModelInteractiveAsync(m);
                actions.Children.Add(dl);
            }
            else
            {
                var use = new Button { Content = "选用", Margin = new Thickness(0, 0, 8, 0), IsEnabled = !busy };
                use.Click += (_, _) =>
                {
                    if (m.Kind == CutoutModelKind.Upscale)
                    {
                        UpscaleModelPicker.SelectedIndex = Array.IndexOf(CutoutEngine.UpscaleModels, m);
                        UpscaleTab.IsChecked = true;
                    }
                    else
                    {
                        int idx = Array.IndexOf(CutoutEngine.ImageModels, m);
                        ModelPicker.SelectedIndex = idx;
                        VideoModelPicker.SelectedIndex = idx;
                        SpriteModelPicker.SelectedIndex = idx;
                        if (m.Tags.Contains("序列帧")) SpriteTab.IsChecked = true;
                        else WorkTab.IsChecked = true;
                    }
                };
                var del = new Button { Content = "删除", IsEnabled = !busy };
                del.Click += (_, _) =>
                {
                    try { engine.DeleteModel(m); Status.Text = $"已删除 {m.Name}。"; RefreshModelCards(); }
                    catch { Status.Text = "删除失败，请稍后重试。"; }
                };
                actions.Children.Add(use);
                actions.Children.Add(del);
            }
            DockPanel.SetDock(actions, Dock.Right);
            dock.Children.Add(actions);

            var left = new StackPanel();
            string fit = $"{CutoutEngine.VramRequirement(m)} · {CutoutEngine.FitTag(m, gpu)}";
            var title = new TextBlock { Text = $"{m.Name}   ·   {(installed ? "已就绪" : "未下载")}", Style = (Style)FindResource("H2") };

            var tagWrap = new WrapPanel { Margin = new Thickness(0, 7, 0, 2) };
            foreach (var tag in m.Tags)
                tagWrap.Children.Add(MakeModelTagPill(tag));

            var desc = new TextBlock { Text = $"{fit}   ·   {m.SizeHint}\n{m.Description}", Style = (Style)FindResource("Minor"), LineHeight = 20, Margin = new Thickness(0, 5, 0, 0) };
            left.Children.Add(title);
            left.Children.Add(tagWrap);
            left.Children.Add(desc);
            dock.Children.Add(left);

            card.Child = dock;
            ModelCards.Children.Add(card);
        }

        if (ModelCards.Children.Count == 0)
        {
            ModelCards.Children.Add(new TextBlock
            {
                Text = "当前筛选条件下没有模型。",
                Style = (Style)FindResource("Minor"),
                Margin = new Thickness(4, 12, 0, 0)
            });
        }
    }

    static Border MakeModelTagPill(string tag)
    {
        (System.Windows.Media.Color bg, System.Windows.Media.Color fg) = tag switch
        {
            "图片抠图" => (System.Windows.Media.Color.FromArgb(46, 46, 196, 146), System.Windows.Media.Color.FromRgb(94, 234, 190)),
            "视频抠图" => (System.Windows.Media.Color.FromArgb(46, 77, 150, 255), System.Windows.Media.Color.FromRgb(138, 190, 255)),
            "序列帧" => (System.Windows.Media.Color.FromArgb(46, 168, 118, 255), System.Windows.Media.Color.FromRgb(203, 174, 255)),
            "超分放大" => (System.Windows.Media.Color.FromArgb(50, 236, 98, 145), System.Windows.Media.Color.FromRgb(255, 146, 184)),
            "精细发丝" or "半透明薄纱" or "毛发飘带" or "4×放大" or "2×放大" => (System.Windows.Media.Color.FromArgb(46, 255, 169, 77), System.Windows.Media.Color.FromRgb(255, 206, 128)),
            _ => (System.Windows.Media.Color.FromArgb(36, 160, 174, 192), System.Windows.Media.Color.FromRgb(196, 206, 218))
        };
        return new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(bg),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(70, fg.R, fg.G, fg.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 4),
            Child = new TextBlock
            {
                Text = tag,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new System.Windows.Media.SolidColorBrush(fg)
            }
        };
    }

    void BuildCudaEnvCard()
    {
        // 1. 存储路径卡片（默认放软件根目录 Data\，不占 C 盘，支持自定义目录与指定已有 CUDA 目录）
        var storageCard = new Border { Style = (Style)FindResource("Sheet"), Padding = new Thickness(20, 14, 20, 14), Margin = new Thickness(0, 0, 0, 12) };
        var sDock = new DockPanel();
        var sActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };

        var pickRootBtn = new Button { Content = "更换目录", Margin = new Thickness(0, 0, 8, 0), IsEnabled = !busy };
        pickRootBtn.Click += (_, _) =>
        {
            using var dlg = new Forms.FolderBrowserDialog
            {
                Description = "选择模型与 CUDA 运行库存目录（推荐放在 D 盘或软件根目录）",
                UseDescriptionForTitle = true,
                InitialDirectory = Directory.Exists(engine.StorageRoot) ? engine.StorageRoot : AppContext.BaseDirectory
            };
            if (dlg.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath)) return;
            app.Settings.CutoutRoot = dlg.SelectedPath;
            app.Save();
            Status.Text = $"已更改模型与 CUDA 存储目录为：{dlg.SelectedPath}（新下载将直接存入此目录）。";
            RefreshModelCards();
        };
        var pickExtCudaBtn = new Button { Content = string.IsNullOrEmpty(engine.ExternalCudaDir) ? "复用已有 CUDA 目录" : "清除外部 CUDA", IsEnabled = !busy };
        pickExtCudaBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(engine.ExternalCudaDir))
            {
                app.Settings.ExternalCudaDir = null;
                app.Save();
                Status.Text = "已清除手动指定的外部 CUDA 目录。";
                RefreshModelCards();
                return;
            }
            using var dlg = new Forms.FolderBrowserDialog
            {
                Description = "选择电脑里已有的 CUDA / cuDNN / PyTorch DLL 目录（可跳过重复下载）",
                UseDescriptionForTitle = true
            };
            if (dlg.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath)) return;
            app.Settings.ExternalCudaDir = dlg.SelectedPath;
            app.Save();
            Status.Text = $"已添加外部 CUDA 扫描目录：{dlg.SelectedPath}。";
            RefreshModelCards();
        };
        sActions.Children.Add(pickRootBtn);
        sActions.Children.Add(pickExtCudaBtn);
        DockPanel.SetDock(sActions, Dock.Right);
        sDock.Children.Add(sActions);

        string freeHint = "";
        try
        {
            string? driveRoot = Path.GetPathRoot(Path.GetFullPath(engine.StorageRoot));
            if (!string.IsNullOrEmpty(driveRoot))
            {
                var di = new DriveInfo(driveRoot);
                freeHint = $"（{driveRoot.TrimEnd('\\')} 剩余 {di.AvailableFreeSpace / (1024.0 * 1024 * 1024):0.1} GB）";
            }
        }
        catch { }
        var sLeft = new StackPanel();
        sLeft.Children.Add(new TextBlock { Text = $"模型与运行库存储目录   ·   不占 C 盘", Style = (Style)FindResource("H2") });
        string extLine = string.IsNullOrEmpty(engine.ExternalCudaDir) ? "" : $"\n外部复用 CUDA 目录：{engine.ExternalCudaDir}";
        sLeft.Children.Add(new TextBlock
        {
            Text = $"当前目录：{engine.StorageRoot} {freeHint}{extLine}\n默认直接存放在软件根目录下的 Data 文件夹中，绿色版升级时不会删除。",
            Style = (Style)FindResource("Minor"),
            LineHeight = 20,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        sDock.Children.Add(sLeft);
        storageCard.Child = sDock;
        EnvCardHost.Children.Add(storageCard);

        // 2. CUDA 加速环境卡片
        var cuda = engine.DetectCuda();
        var card = new Border { Style = (Style)FindResource("Sheet"), Padding = new Thickness(20, 16, 20, 16), Margin = new Thickness(0, 0, 0, 14) };
        var dock = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };

        if (cuda.IsNvidiaGpu)
        {
            if (!cuda.Ready)
            {
                var installBtn = new Button { Content = "一键安装 CUDA 环境", Style = (Style)FindResource("Main"), IsEnabled = !busy };
                installBtn.Click += InstallCuda;
                actions.Children.Add(installBtn);
            }
            else
            {
                var openBtn = new Button { Content = "打开目录", Margin = new Thickness(0, 0, 8, 0), IsEnabled = !busy };
                openBtn.Click += (_, _) =>
                {
                    try
                    {
                        Directory.CreateDirectory(cuda.InstallDir);
                        Process.Start(new ProcessStartInfo(cuda.InstallDir) { UseShellExecute = true });
                    }
                    catch { Status.Text = "无法打开 CUDA 运行库目录。"; }
                };
                var delBtn = new Button { Content = "卸载环境", IsEnabled = !busy };
                delBtn.Click += (_, _) =>
                {
                    try
                    {
                        engine.UninstallCuda();
                        Status.Text = "已卸载 FlyBox 独立 CUDA 运行库。";
                        RefreshModelCards();
                    }
                    catch (Exception ex) { Status.Text = ex.Message; }
                };
                actions.Children.Add(openBtn);
                actions.Children.Add(delBtn);
            }
        }

        DockPanel.SetDock(actions, Dock.Right);
        dock.Children.Add(actions);

        var left = new StackPanel();
        string badge = !cuda.IsNvidiaGpu
            ? "DirectML 模式"
            : cuda.Ready
                ? (engine.NeedsRestartForCuda ? "已安装（重启 FlyBox 生效）" : "CUDA 已就绪")
                : "未安装";
        var title = new TextBlock { Text = $"GPU 加速环境（NVIDIA CUDA）   ·   {badge}", Style = (Style)FindResource("H2") };
        string detail = !cuda.IsNvidiaGpu
            ? "未检测到 NVIDIA 显卡，当前使用 Windows DirectML 加速（无需安装 CUDA）。"
            : cuda.Ready
                ? $"已启用 CUDA 12 + cuDNN 9 加速（BEN3 / BEN2 / BiRefNet 均可用显卡满速推理）。\n运行库目录：{cuda.InstallDir}"
                : $"检测到 {gpu.ShortName}，缺少：{string.Join("、", cuda.MissingItems)}。\n点击右侧按钮将自动下载精简运行库到 {cuda.InstallDir}（复用本机已有 CUDA，不影响系统环境）。";
        var desc = new TextBlock { Text = detail, Style = (Style)FindResource("Minor"), LineHeight = 20, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        left.Children.Add(title);
        left.Children.Add(desc);
        dock.Children.Add(left);

        card.Child = dock;
        EnvCardHost.Children.Add(card);

        // 3. 显卡与 FFmpeg 依赖状态卡片
        string? ff = FFmpegLocator.Find();
        var hwCard = new Border { Style = (Style)FindResource("Sheet"), Padding = new Thickness(20, 14, 20, 14), Margin = new Thickness(0, 0, 0, 12) };
        var hwStack = new StackPanel();
        hwStack.Children.Add(new TextBlock { Text = $"硬件与编解码组件   ·   {(ff != null ? "全部就绪" : "缺少 FFmpeg")}", Style = (Style)FindResource("H2") });
        string gpuDesc = gpu.HasGpu ? $"{gpu.Name}（{gpu.VramGb:0.#} GB 显存）" : "未检测到独立显卡（将使用 CPU）";
        string ffDesc = ff != null ? $"FFmpeg 已就绪：{ff}" : "FFmpeg 未安装（视频抠图与序列帧工坊需要 FFmpeg，可在偏好设置一键安装）";
        hwStack.Children.Add(new TextBlock
        {
            Text = $"显卡：{gpuDesc}\n{ffDesc}\n当前已加载会话：{engine.LoadedSummary}",
            Style = (Style)FindResource("Minor"),
            LineHeight = 20,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        hwCard.Child = hwStack;
        EnvCardHost.Children.Add(hwCard);
    }

    async void InstallCuda(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        SetBusy(true, true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        currentOp = cts;
        var progress = new Progress<(double Percent, string Text)>(p =>
        {
            BusyBar.IsIndeterminate = p.Percent <= 0;
            BusyBar.Value = p.Percent;
            Status.Text = p.Text;
        });
        try
        {
            Status.Text = "正在检测并准备安装 CUDA 加速环境…";
            await engine.InstallCudaAsync(progress, cts.Token);
            Status.Text = engine.NeedsRestartForCuda
                ? "CUDA 加速环境已安装就绪！因本次已使用过 DirectML，请重启 FlyBox 生效。"
                : "CUDA 加速环境已就绪，现在可以直接使用 BEN3 等模型进行 GPU 加速抠图！";
        }
        catch (OperationCanceledException)
        {
            Status.Text = "已取消 CUDA 环境安装。";
        }
        catch (Exception ex)
        {
            Status.Text = $"CUDA 环境安装失败：{ex.Message}（可在「媒体下载 → 引擎与设置」检查网络代理）。";
        }
        finally
        {
            currentOp = null;
            SetBusy(false, false);
            RefreshModelCards();
        }
    }

    async Task<bool> DownloadModelInteractiveAsync(CutoutModelSpec model)
    {
        if (busy) return false;
        SetBusy(true, true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        currentOp = cts;
        var progress = new Progress<(double Percent, string Text)>(p =>
        {
            BusyBar.IsIndeterminate = p.Percent <= 0;
            BusyBar.Value = p.Percent;
            Status.Text = p.Text;
        });
        try
        {
            Status.Text = $"正在连接下载 {model.Name}…";
            await engine.DownloadModelAsync(model, progress, cts.Token);
            Status.Text = $"{model.Name} 下载完成，可以开始抠图了。";
            return true;
        }
        catch (OperationCanceledException)
        {
            Status.Text = "已取消模型下载。";
            return false;
        }
        catch (Exception ex)
        {
            Status.Text = $"模型下载失败：{ex.Message}（可在「媒体下载 → 引擎与设置」检查网络代理）。";
            return false;
        }
        finally
        {
            currentOp = null;
            SetBusy(false, false);
            RefreshModelCards();
        }
    }

    void SetBusy(bool active, bool showBar, bool cancellableVideo = false, bool cancellableSprite = false)
    {
        busy = active;
        ModelPicker.IsEnabled = PasteBtn.IsEnabled = PickBtn.IsEnabled = UseCpuCheck.IsEnabled = !active;
        if (ReleaseVramBtn != null) ReleaseVramBtn.IsEnabled = !active && engine.HasLoadedSession;
        if (InstallCudaSideBtn != null) InstallCudaSideBtn.IsEnabled = !active;
        VideoModelPicker.IsEnabled = VideoFormatPicker.IsEnabled = VideoHeightPicker.IsEnabled = VideoFpsPicker.IsEnabled = PickVideoBtn.IsEnabled = !active;
        RunBtn.IsEnabled = !active;
        RunVideoBtn.IsEnabled = !active || cancellableVideo;
        if (cancellableVideo && active) RunVideoBtn.Content = "停止抠图";
        if (UpscaleRunBtn != null)
        {
            UpscaleModelPicker.IsEnabled = UpscaleOutScalePicker.IsEnabled = UpscalePasteBtn.IsEnabled = UpscalePickBtn.IsEnabled = !active;
            UpscaleRunBtn.IsEnabled = !active;
        }
        if (SpriteExtractBtn != null)
        {
            SpritePickVideoBtn.IsEnabled = SpritePickPngsBtn.IsEnabled = SpriteModelPicker.IsEnabled =
                SpriteSkipCutoutCheck.IsEnabled = Step1Btn.IsEnabled =
                SpriteExportDollGameBtn.IsEnabled = SpriteExportPhaserBtn.IsEnabled = SpriteExportPngBtn.IsEnabled = !active;
            Step2Btn.IsEnabled = !active && spriteFrames.Count > 0;
            Step3Btn.IsEnabled = !active && spriteFrames.Count > 0;
            SpriteExtractBtn.IsEnabled = !active || cancellableSprite;
            if (cancellableSprite && active) SpriteExtractBtn.Content = "停止抠图";
            else UpdateStep1Summary();
        }
        BusyBar.Visibility = showBar ? Visibility.Visible : Visibility.Collapsed;
        if (showBar) { BusyBar.IsIndeterminate = true; BusyBar.Value = 0; }
        if (!active) UpdateRunButtonLabel();
    }

    void WindowDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void WindowDrop(object sender, DragEventArgs e)
    {
        if (busy) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            string ext = Path.GetExtension(files[0]).ToLowerInvariant();
            bool isVideo = ext is ".mp4" or ".webm" or ".mov" or ".mkv" or ".avi" or ".gif";
            if (SpriteTab.IsChecked == true)
            {
                if (isVideo) LoadSpriteSourceVideo(files[0], autoSkipCutout: ext == ".webm");
                else LoadSpriteSourcePngs(files);
                return;
            }
            if (UpscaleTab.IsChecked == true && !isVideo)
            {
                LoadUpscaleFromFile(files[0]);
                return;
            }
            if (isVideo)
                LoadVideoFile(files[0]);
            else
                LoadSourceFromFile(files[0]);
        }
    }

    void PickVideo(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要抠图的视频",
            Filter = "视频文件 (*.mp4;*.webm;*.mov;*.mkv;*.avi;*.gif)|*.mp4;*.webm;*.mov;*.mkv;*.avi;*.gif|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true) LoadVideoFile(dlg.FileName);
    }

    void LoadVideoFile(string path)
    {
        videoInputPath = path;
        videoOutputPath = null;
        RevealVideoBtn.Visibility = Visibility.Collapsed;
        SendVideoToSpriteBtn.Visibility = Visibility.Collapsed;
        VideoFileLabel.Text = path;
        VideoTab.IsChecked = true;
        try
        {
            string? ff = FFmpegLocator.Find();
            if (ff == null)
            {
                VideoProbeLabel.Text = "未检测到 FFmpeg，请先在偏好设置中一键安装必需组件。";
                return;
            }
            var info = VideoCutoutEngine.Probe(ff, path);
            VideoProbeLabel.Text = $"分辨率 {info.Width} × {info.Height}   ·   {info.Fps:0.#} FPS   ·   时长 {info.DurationSeconds:0.0} 秒";
            VideoResultTitle.Text = "已加载视频，准备就绪";
            Status.Text = $"已载入视频：{Path.GetFileName(path)}。";
        }
        catch (Exception ex)
        {
            VideoProbeLabel.Text = ex.Message;
            Status.Text = ex.Message;
        }
    }

    async void RunVideoCutout(object sender, RoutedEventArgs e)
    {
        if (busy && currentOp != null)
        {
            currentOp.Cancel();
            return;
        }
        if (string.IsNullOrWhiteSpace(videoInputPath) || !File.Exists(videoInputPath))
        {
            Status.Text = "请先选择或拖入一个视频文件。";
            return;
        }
        var model = SelectedVideoModel;
        if (!engine.IsDownloaded(model))
        {
            bool ok = await DownloadModelInteractiveAsync(model);
            if (!ok) return;
        }

        var format = (VideoCutoutFormat)Math.Clamp(VideoFormatPicker.SelectedIndex, 0, 3);
        string ext = format switch
        {
            VideoCutoutFormat.GreenScreenMp4 => ".mp4",
            VideoCutoutFormat.TransparentWebP => ".webp",
            VideoCutoutFormat.TransparentGif => ".gif",
            _ => ".webm"
        };
        int maxH = VideoHeightPicker.SelectedIndex switch { 1 => 720, 2 => 1080, _ => 0 };
        int targetFps = VideoFpsPicker.SelectedIndex switch { 1 => 15, 2 => 24, 3 => 30, _ => 0 };

        string dir = Path.GetDirectoryName(videoInputPath)!;
        string stem = Path.GetFileNameWithoutExtension(videoInputPath);
        string outPath = Path.Combine(dir, $"{stem}-cutout{ext}");
        for (int i = 1; i < 100 && File.Exists(outPath); i++)
            outPath = Path.Combine(dir, $"{stem}-cutout ({i}){ext}");

        SetBusy(true, true, cancellableVideo: true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        currentOp = cts;
        RevealVideoBtn.Visibility = Visibility.Collapsed;
        VideoResultTitle.Text = $"正在使用 {model.Name} 逐帧抠图…";
        var progress = new Progress<(double Percent, string Text)>(p =>
        {
            BusyBar.IsIndeterminate = p.Percent <= 0;
            BusyBar.Value = p.Percent;
            Status.Text = p.Text;
            VideoResultHint.Text = p.Text;
            UpdateSideInfo();
        });

        try
        {
            var res = await CutoutEngine.RunLowPriorityAsync(() => VideoCutoutEngine.ProcessVideo(
                engine, model, videoInputPath, outPath, format, targetFps, maxH, progress, cts.Token), cts.Token);
            videoOutputPath = res.OutputPath;
            VideoResultTitle.Text = $"完成 · {Path.GetFileName(res.OutputPath)}";
            VideoResultHint.Text = $"共处理 {res.Frames} 帧，耗时 {res.ElapsedMs / 1000.0:0.1} 秒（{res.Provider}）。";
            RevealVideoBtn.Visibility = Visibility.Visible;
            SendVideoToSpriteBtn.Visibility = Visibility.Visible;
            Status.Text = "视频抠图已完成：" + Path.GetFileName(res.OutputPath);
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
            VideoResultTitle.Text = "已取消视频抠图";
            Status.Text = "已取消视频抠图。";
        }
        catch (Exception ex)
        {
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
            VideoResultTitle.Text = "视频抠图失败";
            VideoResultHint.Text = ex.Message;
            Status.Text = "视频抠图失败：" + ex.Message;
        }
        finally
        {
            currentOp = null;
            SetBusy(false, false);
            RefreshModelCards();
            if (!IsVisible && engine.HasLoadedSession) idleUnloadTimer.Start();
        }
    }

    void RevealVideoOutput(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(videoOutputPath) || !File.Exists(videoOutputPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            { UseShellExecute = false, ArgumentList = { "/select,", videoOutputPath } });
        }
        catch { Status.Text = "无法打开文件所在位置。"; }
    }

    void PickFile(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要抠图的图片",
            Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true) LoadSourceFromFile(dlg.FileName);
    }

    void PasteImage(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                if (files.Count > 0 && files[0] is string path && File.Exists(path))
                {
                    LoadSourceFromFile(path);
                    return;
                }
            }
            if (Forms.Clipboard.ContainsImage() && Forms.Clipboard.GetImage() is System.Drawing.Image img)
            {
                using (img)
                {
                    SetSourceBitmap(new Bitmap(img), "clipboard");
                    Status.Text = $"已从剪贴板载入图片（{sourceBitmap!.Width} × {sourceBitmap.Height}）。";
                }
                return;
            }
            Status.Text = "剪贴板里没有图片，请先截图或复制图片文件。";
        }
        catch { Status.Text = "读取剪贴板图片失败，请重试。"; }
    }

    void LoadSourceFromFile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var temp = new Bitmap(fs);
            SetSourceBitmap(new Bitmap(temp), Path.GetFileNameWithoutExtension(path));
            Status.Text = $"已载入：{Path.GetFileName(path)}（{sourceBitmap!.Width} × {sourceBitmap.Height}）。";
            WorkTab.IsChecked = true;
        }
        catch { Status.Text = "无法读取该图片，请确认格式为 PNG / JPG / WebP / BMP。"; }
    }

    void SetSourceBitmap(Bitmap bmp, string name)
    {
        sourceBitmap?.Dispose();
        resultBitmap?.Dispose();
        sourceBitmap = bmp;
        resultBitmap = null;
        sourceFileName = name;
        showingOriginal = true;
        PreviewImage.Source = ToBitmapSource(bmp);
        DropHint.Visibility = Visibility.Collapsed;
        WorkZoomBar.Visibility = Visibility.Visible;
        ResetWorkZoom();
        CompareBtn.IsEnabled = CopyBtn.IsEnabled = SaveBtn.IsEnabled = SendCutoutToUpscaleBtn.IsEnabled = false;
        ResultMeta.Text = $"原图 {bmp.Width} × {bmp.Height}，点击右上角「开始抠图」。";
    }

    async void RunCutout(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (sourceBitmap == null) { Status.Text = "请先拖入、选择或粘贴一张图片。"; return; }

        var model = SelectedModel;
        if (!engine.IsDownloaded(model))
        {
            bool ok = await DownloadModelInteractiveAsync(model);
            if (!ok) return;
        }

        SetBusy(true, true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        currentOp = cts;
        var statusProgress = new Progress<string>(msg => Status.Text = msg);
        Status.Text = $"准备使用 {model.Name} 本地抠图…";
        try
        {
            using var clone = new Bitmap(sourceBitmap);
            var (cutout, provider, ms) = await CutoutEngine.RunLowPriorityAsync(
                () => engine.RemoveBackground(clone, model, cts.Token, onStatus: msg => ((IProgress<string>)statusProgress).Report(msg)),
                cts.Token);
            resultBitmap?.Dispose();
            resultBitmap = cutout;
            showingOriginal = false;
            PreviewImage.Source = ToBitmapSource(resultBitmap);
            CompareBtn.Content = "查看原图";
            CompareBtn.IsEnabled = CopyBtn.IsEnabled = SaveBtn.IsEnabled = SendCutoutToUpscaleBtn.IsEnabled = true;
            ResultMeta.Text = $"完成 · {model.Name} · {provider} · {ms / 1000.0:0.00}s";
            Status.Text = $"抠图完成（耗时 {ms / 1000.0:0.00} 秒，{provider}），可复制或另存为透明 PNG。";
        }
        catch (OperationCanceledException)
        {
            Status.Text = "已取消抠图。";
        }
        catch (Exception ex)
        {
            Status.Text = "抠图失败：" + ex.Message;
        }
        finally
        {
            currentOp = null;
            SetBusy(false, false);
            RefreshModelCards();
            if (!IsVisible && engine.HasLoadedSession) idleUnloadTimer.Start();
        }
    }

    void SwallowMouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    void WorkStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ClampWorkPan();
        ApplyWorkTransform();
    }

    void WorkStageMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sourceBitmap == null) return;
        double factor = e.Delta > 0 ? 1.25 : (1.0 / 1.25);
        var pos = e.GetPosition(WorkPreviewBg);
        SetWorkZoom(workZoom * factor, pos.X, pos.Y);
        e.Handled = true;
    }

    void WorkZoomIn(object sender, RoutedEventArgs e) =>
        SetWorkZoom(workZoom * 1.35, WorkPreviewBg.ActualWidth / 2, WorkPreviewBg.ActualHeight / 2);

    void WorkZoomOut(object sender, RoutedEventArgs e) =>
        SetWorkZoom(workZoom / 1.35, WorkPreviewBg.ActualWidth / 2, WorkPreviewBg.ActualHeight / 2);

    void WorkZoomReset(object sender, RoutedEventArgs e) => ResetWorkZoom();

    void WorkZoomActual(object sender, RoutedEventArgs e)
    {
        if (PreviewImage.Source is not BitmapSource bs) return;
        var baseRect = GetImageDisplayRect(WorkPreviewBg, PreviewImage, 8);
        if (baseRect.Width <= 1) return;
        double dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double target = Math.Max(1.0, (bs.PixelWidth / dpi) / baseRect.Width);
        SetWorkZoom(target, WorkPreviewBg.ActualWidth / 2, WorkPreviewBg.ActualHeight / 2);
    }

    void ResetWorkZoom()
    {
        workZoom = 1.0;
        workPanX = 0;
        workPanY = 0;
        ApplyWorkTransform();
    }

    void SetWorkZoom(double targetZoom, double anchorX, double anchorY)
    {
        if (sourceBitmap == null) return;
        double newZoom = Math.Clamp(targetZoom, 1.0, 20.0);
        if (newZoom <= 1.02)
        {
            ResetWorkZoom();
            return;
        }
        double ratio = newZoom / workZoom;
        workPanX = anchorX - (anchorX - workPanX) * ratio;
        workPanY = anchorY - (anchorY - workPanY) * ratio;
        workZoom = newZoom;
        ClampWorkPan();
        ApplyWorkTransform();
    }

    void ClampWorkPan()
    {
        if (WorkPreviewBg == null) return;
        if (workZoom <= 1.001)
        {
            workZoom = 1.0;
            workPanX = 0;
            workPanY = 0;
            return;
        }
        double w = WorkPreviewBg.ActualWidth;
        double h = WorkPreviewBg.ActualHeight;
        if (w <= 1 || h <= 1) return;
        workPanX = Math.Clamp(workPanX, w * (1.0 - workZoom), 0);
        workPanY = Math.Clamp(workPanY, h * (1.0 - workZoom), 0);
    }

    void ApplyWorkTransform()
    {
        if (WorkScaleTf == null || WorkPanTf == null) return;
        WorkScaleTf.ScaleX = workZoom;
        WorkScaleTf.ScaleY = workZoom;
        WorkPanTf.X = workPanX;
        WorkPanTf.Y = workPanY;
        if (WorkZoomLabel != null)
            WorkZoomLabel.Content = $"{Math.Round(workZoom * 100)}%";
        if (WorkPreviewBg != null)
            WorkPreviewBg.Cursor = workZoom > 1.001 ? (panningWork ? Cursors.ScrollAll : Cursors.Hand) : Cursors.Arrow;
        if (WorkPreviewBg != null && PreviewImage.Source is BitmapSource bs)
        {
            var baseRect = GetImageDisplayRect(WorkPreviewBg, PreviewImage, 8);
            double dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip;
            double native1to1 = baseRect.Width > 1 ? (bs.PixelWidth / dpi) / baseRect.Width : 1.0;
            System.Windows.Media.RenderOptions.SetBitmapScalingMode(
                PreviewImage,
                workZoom > native1to1 * 1.15 ? System.Windows.Media.BitmapScalingMode.NearestNeighbor : System.Windows.Media.BitmapScalingMode.HighQuality);
        }
    }

    void WorkStageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sourceBitmap == null) return;
        if (e.ClickCount == 2)
        {
            ResetWorkZoom();
            return;
        }
        if (workZoom <= 1.001) return;
        panningWork = true;
        workPanStart = e.GetPosition(WorkPreviewBg);
        workPanOriginX = workPanX;
        workPanOriginY = workPanY;
        WorkPreviewBg.CaptureMouse();
        WorkPreviewBg.Cursor = Cursors.ScrollAll;
    }

    void WorkStageMouseMove(object sender, MouseEventArgs e)
    {
        if (!panningWork) return;
        var pos = e.GetPosition(WorkPreviewBg);
        workPanX = workPanOriginX + (pos.X - workPanStart.X);
        workPanY = workPanOriginY + (pos.Y - workPanStart.Y);
        ClampWorkPan();
        ApplyWorkTransform();
    }

    void WorkStageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!panningWork) return;
        panningWork = false;
        WorkPreviewBg.ReleaseMouseCapture();
        ApplyWorkTransform();
    }

    void ToggleCompare(object sender, RoutedEventArgs e)
    {
        if (sourceBitmap == null || resultBitmap == null) return;
        showingOriginal = !showingOriginal;
        PreviewImage.Source = ToBitmapSource(showingOriginal ? sourceBitmap : resultBitmap);
        CompareBtn.Content = showingOriginal ? "查看抠图" : "查看原图";
    }

    void CopyResult(object sender, RoutedEventArgs e)
    {
        if (resultBitmap == null) return;
        try
        {
            using var pngStream = new MemoryStream();
            resultBitmap.Save(pngStream, ImageFormat.Png);
            var data = new Forms.DataObject();
            data.SetData("PNG", false, new MemoryStream(pngStream.ToArray()));
            data.SetData(Forms.DataFormats.Bitmap, true, resultBitmap);
            Forms.Clipboard.SetDataObject(data, true, 5, 60);
            Status.Text = "已复制透明 PNG 到剪贴板。";
        }
        catch { Status.Text = "剪贴板繁忙，请重试或直接另存为 PNG。"; }
    }

    void SaveResult(object sender, RoutedEventArgs e)
    {
        if (resultBitmap == null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存透明 PNG",
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = $"{sourceFileName ?? "FlyBox"}-cutout.png"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            resultBitmap.Save(dlg.FileName, ImageFormat.Png);
            Status.Text = "已保存：" + Path.GetFileName(dlg.FileName);
        }
        catch { Status.Text = "保存失败，请检查目录权限。"; }
    }

    void OpenModelsFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = engine.ModelsDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch { Status.Text = "无法打开模型目录。"; }
    }

    static BitmapImage ToBitmapSource(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        ms.Position = 0;
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze();
        return img;
    }
}
