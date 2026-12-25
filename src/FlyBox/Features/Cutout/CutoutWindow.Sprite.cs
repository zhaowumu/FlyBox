using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace FlyBox;

public partial class CutoutWindow
{
    enum Step2ViewMode { Compare, Cutout, Original }
    enum RangeDragTarget { None, InHandle, OutHandle, Playhead }

    static readonly (string Key, string Label, bool Loop)[] DollGameActionPresets =
    [
        ("idle", "战斗待机", true),
        ("run", "跑动", true),
        ("attack", "普攻", false),
        ("skill", "施法", false),
        ("hit", "受击", false),
        ("victory", "胜利", false),
        ("defeat", "倒地", false),
    ];

    readonly List<SpriteFrame> spriteFrames = [];
    readonly Dictionary<int, BitmapImage> spritePreviewCache = [];
    readonly Dictionary<int, BitmapImage> spriteOrigCache = [];
    readonly Dictionary<int, BitmapImage> sourcePreviewCache = [];
    readonly List<Border> spriteThumbCards = [];
    readonly DispatcherTimer spritePlayTimer = new();

    VideoPreviewSession? sourcePreview;
    string? spriteVideoPath;
    string[]? spritePngPaths;

    int spriteStep = 1; // 1 = 选段与框选, 2 = 精修与对比, 3 = 拼图预览与导出
    int extractFps = 12;
    int gridCols = 0; // 0 = 自动
    SpriteAlignMode spriteAlign = SpriteAlignMode.PreserveMotionUnion;
    Step2ViewMode step2View = Step2ViewMode.Compare;
    int step2BgIndex = 0;
    bool spritePingPong;

    // Step 1 原视频状态
    int sourceCurrentIndex;
    int sourceInIndex;
    int sourceOutIndex;
    RangeDragTarget rangeDrag = RangeDragTarget.None;
    RectangleF? spriteRoi;
    bool draggingRoi;
    WpfPoint roiDragStart;

    // Step 2 & 3 序列帧状态
    int spriteCurrentIndex;
    int step3LoopPos;
    double compareSplit = 0.5;
    bool draggingSplit;
    bool pickFootMode;
    bool draggingFoot;
    PointF? customFootNorm; // 归一化脚底落点 (0..1)，null 表示自动居中
    bool spritePlaying;
    SpriteLayoutMetrics? spriteMetrics;

    void InitSpriteStudio()
    {
        spritePlayTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / 12.0);
        spritePlayTimer.Tick += (_, _) =>
        {
            if (spriteStep == 1)
                StepSourceFrame(1, loopInRange: true);
            else if (spriteStep == 2)
                StepSpriteFrame(1, onlyEnabled: true);
            else if (spriteStep == 3)
                TickStep3MiniLoop();
        };
        UpdateFpsButtons();
        UpdateAlignButtons();
        UpdateColsButtons();
        UpdateStep2ViewButtons();
        UpdateBgChipButtons();
        SetSpriteStep(1);
    }

    void RefreshSpriteVisuals()
    {
        if (spriteStep == 1)
        {
            RedrawRangeCanvas();
            RedrawStep1Roi();
        }
        else if (spriteStep == 2)
        {
            ApplyStep2CompareClip();
            RedrawStep2Overlay();
        }
        else if (spriteStep == 3)
        {
            RebuildStep3SheetPreview();
        }
    }

    void SetSpriteStep(int step)
    {
        if (step > 1 && spriteFrames.Count == 0) step = 1;
        spriteStep = step;
        StopSpritePlayback();

        SpriteStep1Grid.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        SpriteStep2Grid.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        SpriteStep3Grid.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;

        UpdateStepperStyles();

        if (step == 1)
        {
            UpdateStep1Summary();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                RedrawRangeCanvas();
                RedrawStep1Roi();
            });
        }
        else if (step == 2)
        {
            InvalidateSpritePreview();
            ShowSpriteFrame(spriteCurrentIndex);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                ApplyStep2CompareClip();
                RedrawStep2Overlay();
            });
        }
        else if (step == 3)
        {
            InvalidateSpritePreview();
            RebuildStep3SheetPreview();
            step3LoopPos = 0;
            spritePlaying = true;
            spritePlayTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, SpritePlayFpsSlider.Value));
            spritePlayTimer.Start();
            TickStep3MiniLoop();
        }
    }

    void UpdateStepperStyles()
    {
        if (Step1Btn == null) return;
        bool hasResult = spriteFrames.Count > 0;
        Step2Btn.IsEnabled = !busy && hasResult;
        Step3Btn.IsEnabled = !busy && hasResult;

        var activeBg = (System.Windows.Media.Brush)FindResource("PrimaryBrush");
        var normalBg = (System.Windows.Media.Brush)FindResource("SoftBrush");
        var activeFg = System.Windows.Media.Brushes.White;
        var normalFg = (System.Windows.Media.Brush)FindResource("SecondaryBrush");

        void StyleStep(Button btn, int num)
        {
            bool cur = spriteStep == num;
            btn.Background = cur ? activeBg : normalBg;
            btn.Foreground = cur ? activeFg : normalFg;
        }
        StyleStep(Step1Btn, 1);
        StyleStep(Step2Btn, 2);
        StyleStep(Step3Btn, 3);
    }

    void GoSpriteStep1(object sender, RoutedEventArgs e) => SetSpriteStep(1);
    void GoSpriteStep2(object sender, RoutedEventArgs e) => SetSpriteStep(2);
    void GoSpriteStep3(object sender, RoutedEventArgs e) => SetSpriteStep(3);

    void ClearSpriteFrames()
    {
        StopSpritePlayback();
        foreach (var f in spriteFrames) f.Dispose();
        spriteFrames.Clear();
        spritePreviewCache.Clear();
        spriteOrigCache.Clear();
        spriteThumbCards.Clear();
        spriteMetrics = null;
        spriteCurrentIndex = 0;
        customFootNorm = null;
        pickFootMode = false;
        UpdateFootModeUi();
        if (SpriteTimelineStrip != null) SpriteTimelineStrip.Children.Clear();
        if (Step2CutoutImage != null) Step2CutoutImage.Source = null;
        if (Step2OrigImage != null) Step2OrigImage.Source = null;
        if (Step2OnionImage != null) Step2OnionImage.Source = null;
        if (Step3SheetPreviewImage != null) Step3SheetPreviewImage.Source = null;
        if (Step3MiniLoopImage != null) Step3MiniLoopImage.Source = null;
        UpdateStepperStyles();
    }

    void ClearSourcePreview()
    {
        StopSpritePlayback();
        sourcePreview?.Dispose();
        sourcePreview = null;
        sourcePreviewCache.Clear();
        spriteRoi = null;
        sourceCurrentIndex = 0;
        sourceInIndex = 0;
        sourceOutIndex = 0;
        if (Step1VideoImage != null) Step1VideoImage.Source = null;
        if (Step1GhostImage != null) { Step1GhostImage.Source = null; Step1GhostImage.Visibility = Visibility.Collapsed; }
        if (Step1LoopGhostCheck != null) Step1LoopGhostCheck.IsChecked = false;
        if (Step1EmptyHint != null) Step1EmptyHint.Visibility = Visibility.Visible;
        if (SpriteClearRoiBtn != null) SpriteClearRoiBtn.Visibility = Visibility.Collapsed;
        RedrawRangeCanvas();
        RedrawStep1Roi();
        UpdateStep1Summary();
    }

    void StopSpritePlayback()
    {
        spritePlaying = false;
        spritePlayTimer.Stop();
        if (Step1PlayBtn != null) Step1PlayBtn.Content = "▶ 播放";
        if (Step2PlayBtn != null) Step2PlayBtn.Content = "▶ 播放";
    }

    void SendVideoToSprite(object sender, RoutedEventArgs e)
    {
        string? target = !string.IsNullOrWhiteSpace(videoOutputPath) && File.Exists(videoOutputPath)
            ? videoOutputPath
            : videoInputPath;
        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target)) return;
        bool alreadyTransparent = target == videoOutputPath && System.IO.Path.GetExtension(target).Equals(".webm", StringComparison.OrdinalIgnoreCase);
        SpriteTab.IsChecked = true;
        LoadSpriteSourceVideo(target, autoSkipCutout: alreadyTransparent);
    }

    void SpritePickVideo(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择角色动作视频",
            Filter = "视频文件 (*.mp4;*.webm;*.mov;*.mkv;*.avi;*.gif)|*.mp4;*.webm;*.mov;*.mkv;*.avi;*.gif|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
            LoadSpriteSourceVideo(dlg.FileName, autoSkipCutout: System.IO.Path.GetExtension(dlg.FileName).Equals(".webm", StringComparison.OrdinalIgnoreCase));
    }

    void SpritePickPngs(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择多张 PNG / 图片序列",
            Multiselect = true,
            Filter = "图片文件 (*.png;*.webp;*.jpg;*.jpeg;*.bmp)|*.png;*.webp;*.jpg;*.jpeg;*.bmp|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
            LoadSpriteSourcePngs(dlg.FileNames);
    }

    async void LoadSpriteSourceVideo(string path, bool autoSkipCutout)
    {
        if (busy) return;
        spriteVideoPath = path;
        spritePngPaths = null;
        SpriteSkipCutoutCheck.IsChecked = autoSkipCutout;
        ApplyInferredActionPreset(System.IO.Path.GetFileNameWithoutExtension(path));
        SpriteSourceLabel.Text = System.IO.Path.GetFileName(path);

        ClearSpriteFrames();
        ClearSourcePreview();
        SetSpriteStep(1);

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
            var preview = await CutoutEngine.RunLowPriorityAsync(() =>
                SpriteSheetEngine.DecodeVideoPreview(path, progress, cts.Token), cts.Token);
            sourcePreview = preview;
            sourceCurrentIndex = 0;
            sourceInIndex = 0;
            sourceOutIndex = Math.Max(0, preview.Frames.Count - 1);

            Step1EmptyHint.Visibility = Visibility.Collapsed;
            SpritePlayFpsSlider.Value = Math.Clamp(Math.Round(preview.PreviewFps), 4, 30);
            ShowSourceFrame(0);
            UpdateStep1Summary();
            RedrawRangeCanvas();
            Status.Text = "原视频已载入：拖动绿色左右把手截取 1~2 秒循环段，在画面拖动可框选人物，然后点右下角「开始抠图」。";
            SpriteTogglePlay(this, new RoutedEventArgs());
        }
        catch (OperationCanceledException)
        {
            Status.Text = "已取消原视频载入。";
        }
        catch (Exception ex)
        {
            Status.Text = "载入原视频失败：" + ex.Message;
        }
        finally
        {
            currentOp = null;
            SetBusy(false, false);
        }
    }

    void LoadSpriteSourcePngs(string[] files)
    {
        ClearSourcePreview();
        ClearSpriteFrames();
        SetSpriteStep(1);
        spriteVideoPath = null;
        spritePngPaths = files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        bool allPng = spritePngPaths.All(f => System.IO.Path.GetExtension(f).Equals(".png", StringComparison.OrdinalIgnoreCase));
        SpriteSkipCutoutCheck.IsChecked = allPng;
        ApplyInferredActionPreset(System.IO.Path.GetFileNameWithoutExtension(spritePngPaths[0]));
        SpriteSourceLabel.Text = $"PNG 序列 ({spritePngPaths.Length} 张)";
        Step1SummaryRange.Text = $"已选 {spritePngPaths.Length} 张图片序列";
        Step1SummaryRoi.Text = allPng ? "已自动勾选「跳过抠图」，直接点开始导入" : "将逐张执行 AI 抠图";
        SpriteExtractBtn.Content = allPng ? $"导入 {spritePngPaths.Length} 张 PNG →" : $"✂️ 抠图 {spritePngPaths.Length} 张图片 →";
        Status.Text = "已选择图片序列，点击右下角按钮进入第 2 步。";
    }

    // ==================== 步骤 ①：原视频播放、双把手时间轴、ROI 框选 ====================

    BitmapImage GetSourceFrameImage(int idx)
    {
        if (sourcePreviewCache.TryGetValue(idx, out var cached)) return cached;
        var src = ToBitmapSource(sourcePreview!.Frames[idx].Bitmap);
        sourcePreviewCache[idx] = src;
        return src;
    }

    void ShowSourceFrame(int idx)
    {
        if (sourcePreview == null || sourcePreview.Frames.Count == 0) return;
        sourceCurrentIndex = Math.Clamp(idx, 0, sourcePreview.Frames.Count - 1);
        Step1VideoImage.Source = GetSourceFrameImage(sourceCurrentIndex);
        var f = sourcePreview.Frames[sourceCurrentIndex];
        Step1TimeLabel.Text = $"{f.TimeSeconds:0.00}s / {sourcePreview.Probe.DurationSeconds:0.1}s · 第 {sourceCurrentIndex + 1}/{sourcePreview.Frames.Count} 帧";
        Step1StageMeta.Text = $"原视频 {sourcePreview.Probe.Width}×{sourcePreview.Probe.Height} · {sourcePreview.Probe.Fps:0.#} FPS" +
            (spriteRoi != null ? "  ·  已框选人物区域" : "  ·  在画面按住左键拖动可框选人物区域");
        UpdateStep1LoopGhost();
        RedrawRangeCanvas();
        RedrawStep1Roi();
    }

    void UpdateStep1LoopGhost()
    {
        if (Step1GhostImage == null) return;
        bool show = sourcePreview != null && sourcePreview.Frames.Count > 1
            && (rangeDrag == RangeDragTarget.OutHandle || Step1LoopGhostCheck?.IsChecked == true)
            && sourceCurrentIndex != sourceInIndex;
        if (show)
        {
            Step1GhostImage.Source = GetSourceFrameImage(sourceInIndex);
            Step1GhostImage.Visibility = Visibility.Visible;
        }
        else
        {
            Step1GhostImage.Visibility = Visibility.Collapsed;
        }
    }

    void Step1LoopGhostChanged(object sender, RoutedEventArgs e) => UpdateStep1LoopGhost();

    void SpriteAutoFindLoop(object sender, RoutedEventArgs e)
    {
        if (sourcePreview == null || sourcePreview.Frames.Count < 4)
        {
            Status.Text = "请先载入视频后再自动寻找循环点。";
            return;
        }
        StopSpritePlayback();
        var (bestEnd, matchPct) = SpriteSheetEngine.FindBestLoopEndFrame(sourcePreview, sourceInIndex, spriteRoi);
        sourceOutIndex = bestEnd;
        if (Step1LoopGhostCheck != null) Step1LoopGhostCheck.IsChecked = true;
        ShowSourceFrame(sourceOutIndex);
        UpdateStep1Summary();
        double dur = Math.Max(0.05, sourcePreview.Frames[sourceOutIndex].TimeSeconds - sourcePreview.Frames[sourceInIndex].TimeSeconds + 1.0 / Math.Max(1, sourcePreview.PreviewFps));
        Status.Text = $"已找到最佳循环终点：第 {sourceOutIndex + 1} 帧（循环时长 {dur:0.2}s · 首尾匹配度 {matchPct:0}%），已叠加起点虚影方便肉眼复核。";
    }

    void SpriteAutoDetectRoi(object sender, RoutedEventArgs e)
    {
        if (sourcePreview == null || sourcePreview.Frames.Count == 0)
        {
            Status.Text = "请先载入视频后再自动框选人物区域。";
            return;
        }
        StopSpritePlayback();
        var detected = SpriteSheetEngine.DetectAutoRoi(sourcePreview, sourceInIndex, sourceOutIndex);
        if (detected == null)
        {
            Status.Text = "画面变化太小或背景过于复杂，未能自动框出人物，请直接在画面按住左键手动框选。";
            return;
        }
        spriteRoi = detected;
        SpriteClearRoiBtn.Visibility = Visibility.Visible;
        UpdateStep1Summary();
        RedrawStep1Roi();
        int pw = (int)Math.Round(detected.Value.Width * sourcePreview.Probe.Width);
        int ph = (int)Math.Round(detected.Value.Height * sourcePreview.Probe.Height);
        Status.Text = $"已自动框选整段动作人物活动区域（{pw} × {ph} px，已预留安全边距），可直接拖动画面重新框选。";
    }

    void StepSourceFrame(int delta, bool loopInRange)
    {
        if (sourcePreview == null || sourcePreview.Frames.Count == 0) return;
        int lo = loopInRange ? sourceInIndex : 0;
        int hi = loopInRange ? sourceOutIndex : sourcePreview.Frames.Count - 1;
        if (hi < lo) { lo = 0; hi = sourcePreview.Frames.Count - 1; }
        int next = sourceCurrentIndex + delta;
        if (next > hi) next = lo;
        else if (next < lo) next = hi;
        ShowSourceFrame(next);
    }

    void PickExtractFps(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int v))
        {
            extractFps = v;
            UpdateFpsButtons();
            UpdateStep1Summary();
        }
    }

    void UpdateFpsButtons()
    {
        if (FpsBtn12 == null) return;
        StyleSegmentGroup([(FpsBtn12, 12), (FpsBtn15, 15), (FpsBtn24, 24), (FpsBtnSrc, 0)], extractFps);
    }

    void UpdateStep1Summary()
    {
        if (Step1SummaryRange == null) return;
        if (sourcePreview == null || sourcePreview.Frames.Count == 0)
        {
            if (spritePngPaths is { Length: > 0 }) return;
            Step1SummaryRange.Text = "尚未载入视频";
            Step1SummaryRoi.Text = "裁剪区域：全画面（载入后可在画面框选）";
            SpriteExtractBtn.Content = "✂️ 开始抠图 →";
            return;
        }
        double startSec = sourcePreview.Frames[sourceInIndex].TimeSeconds;
        double endSec = sourcePreview.Frames[sourceOutIndex].TimeSeconds + (1.0 / Math.Max(1, sourcePreview.PreviewFps));
        double dur = Math.Max(0.05, endSec - startSec);
        double fps = extractFps > 0 ? Math.Min(extractFps, Math.Max(1, sourcePreview.Probe.Fps)) : Math.Clamp(sourcePreview.Probe.Fps, 1, 30);
        int est = Math.Max(1, (int)Math.Ceiling(dur * fps));

        Step1SummaryRange.Text = $"{startSec:0.00}s ~ {endSec:0.00}s（{dur:0.00}s · 约 {est} 帧）";
        if (spriteRoi is RectangleF roi)
        {
            int pw = (int)Math.Round(roi.Width * sourcePreview.Probe.Width);
            int ph = (int)Math.Round(roi.Height * sourcePreview.Probe.Height);
            Step1SummaryRoi.Text = $"裁剪区域：已框选 {pw} × {ph} px";
        }
        else
        {
            Step1SummaryRoi.Text = $"裁剪区域：全画面（{sourcePreview.Probe.Width} × {sourcePreview.Probe.Height}）";
        }
        if (!busy)
            SpriteExtractBtn.Content = SpriteSkipCutoutCheck.IsChecked == true ? $"提取约 {est} 帧 →" : $"✂️ 开始抠图（约 {est} 帧）→";
    }

    // 自定义双把手区间轨道绘制与拖拽
    const double TrackPadX = 10;

    void RangeCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RedrawRangeCanvas();

    void RedrawRangeCanvas()
    {
        if (RangeCanvas == null) return;
        RangeCanvas.Children.Clear();
        double w = RangeCanvas.ActualWidth;
        double h = RangeCanvas.ActualHeight;
        if (w < 40 || h < 20) return;

        double trackW = Math.Max(10, w - TrackPadX * 2);
        double cy = h / 2.0;

        // 底轨
        var bg = new System.Windows.Shapes.Rectangle
        {
            Width = trackW,
            Height = 10,
            RadiusX = 5,
            RadiusY = 5,
            Fill = (System.Windows.Media.Brush)FindResource("FieldBrush")
        };
        Canvas.SetLeft(bg, TrackPadX);
        Canvas.SetTop(bg, cy - 5);
        RangeCanvas.Children.Add(bg);

        if (sourcePreview == null || sourcePreview.Frames.Count == 0) return;
        int maxIdx = Math.Max(1, sourcePreview.Frames.Count - 1);
        double inX = TrackPadX + trackW * (sourceInIndex / (double)maxIdx);
        double outX = TrackPadX + trackW * (sourceOutIndex / (double)maxIdx);
        double curX = TrackPadX + trackW * (sourceCurrentIndex / (double)maxIdx);

        // 选中高亮条
        var sel = new System.Windows.Shapes.Rectangle
        {
            Width = Math.Max(4, outX - inX),
            Height = 10,
            RadiusX = 5,
            RadiusY = 5,
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(200, 46, 196, 146))
        };
        Canvas.SetLeft(sel, inX);
        Canvas.SetTop(sel, cy - 5);
        RangeCanvas.Children.Add(sel);

        // 左/右可拖拽把手
        void DrawHandle(double x, string label)
        {
            var pill = new Border
            {
                Width = 14,
                Height = 24,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 196, 146)),
                BorderBrush = System.Windows.Media.Brushes.White,
                BorderThickness = new Thickness(1.2),
                Child = new TextBlock
                {
                    Text = label,
                    Foreground = System.Windows.Media.Brushes.White,
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Canvas.SetLeft(pill, x - 7);
            Canvas.SetTop(pill, cy - 12);
            RangeCanvas.Children.Add(pill);
        }
        DrawHandle(inX, "[");
        DrawHandle(outX, "]");

        // 白色当前播放头
        var needle = new Line
        {
            X1 = curX,
            Y1 = 2,
            X2 = curX,
            Y2 = h - 2,
            Stroke = System.Windows.Media.Brushes.White,
            StrokeThickness = 2
        };
        RangeCanvas.Children.Add(needle);
    }

    int XToSourceIndex(double x)
    {
        if (sourcePreview == null || sourcePreview.Frames.Count <= 1) return 0;
        double trackW = Math.Max(10, RangeCanvas.ActualWidth - TrackPadX * 2);
        double ratio = Math.Clamp((x - TrackPadX) / trackW, 0, 1);
        return (int)Math.Round(ratio * (sourcePreview.Frames.Count - 1));
    }

    void RangeCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sourcePreview == null || sourcePreview.Frames.Count == 0) return;
        StopSpritePlayback();
        double x = e.GetPosition(RangeCanvas).X;
        double trackW = Math.Max(10, RangeCanvas.ActualWidth - TrackPadX * 2);
        int maxIdx = Math.Max(1, sourcePreview.Frames.Count - 1);
        double inX = TrackPadX + trackW * (sourceInIndex / (double)maxIdx);
        double outX = TrackPadX + trackW * (sourceOutIndex / (double)maxIdx);

        double dIn = Math.Abs(x - inX);
        double dOut = Math.Abs(x - outX);
        if (dIn <= 14 && dIn <= dOut) rangeDrag = RangeDragTarget.InHandle;
        else if (dOut <= 14) rangeDrag = RangeDragTarget.OutHandle;
        else rangeDrag = RangeDragTarget.Playhead;

        RangeCanvas.CaptureMouse();
        ApplyRangeDrag(x);
    }

    void RangeCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (rangeDrag == RangeDragTarget.None) return;
        ApplyRangeDrag(e.GetPosition(RangeCanvas).X);
    }

    void RangeCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (rangeDrag == RangeDragTarget.None) return;
        rangeDrag = RangeDragTarget.None;
        RangeCanvas.ReleaseMouseCapture();
        UpdateStep1LoopGhost();
    }

    void ApplyRangeDrag(double x)
    {
        if (sourcePreview == null || sourcePreview.Frames.Count == 0) return;
        int idx = XToSourceIndex(x);
        if (rangeDrag == RangeDragTarget.InHandle)
        {
            sourceInIndex = Math.Min(idx, sourceOutIndex);
            ShowSourceFrame(sourceInIndex);
            UpdateStep1Summary();
        }
        else if (rangeDrag == RangeDragTarget.OutHandle)
        {
            sourceOutIndex = Math.Max(idx, sourceInIndex);
            ShowSourceFrame(sourceOutIndex);
            UpdateStep1Summary();
        }
        else
        {
            ShowSourceFrame(idx);
        }
    }

    void SpriteSetInPoint(object sender, RoutedEventArgs e)
    {
        if (spriteStep != 1 || sourcePreview == null) return;
        sourceInIndex = sourceCurrentIndex;
        if (sourceOutIndex < sourceInIndex) sourceOutIndex = sourceInIndex;
        RedrawRangeCanvas();
        UpdateStep1Summary();
    }

    void SpriteSetOutPoint(object sender, RoutedEventArgs e)
    {
        if (spriteStep != 1 || sourcePreview == null) return;
        sourceOutIndex = sourceCurrentIndex;
        if (sourceInIndex > sourceOutIndex) sourceInIndex = sourceOutIndex;
        RedrawRangeCanvas();
        UpdateStep1Summary();
    }

    void SpriteResetRange(object sender, RoutedEventArgs e)
    {
        if (sourcePreview == null) return;
        sourceInIndex = 0;
        sourceOutIndex = Math.Max(0, sourcePreview.Frames.Count - 1);
        RedrawRangeCanvas();
        UpdateStep1Summary();
    }

    // Step 1 ROI 框选
    static WpfRect GetImageDisplayRect(FrameworkElement stage, System.Windows.Controls.Image image, double margin)
    {
        double cw = stage.ActualWidth;
        double ch = stage.ActualHeight;
        double availW = Math.Max(1, cw - margin * 2);
        double availH = Math.Max(1, ch - margin * 2);
        if (image.Source is not BitmapSource bs || bs.PixelWidth <= 0 || bs.PixelHeight <= 0)
            return new WpfRect(margin, margin, availW, availH);
        double scale = Math.Min(availW / bs.PixelWidth, availH / bs.PixelHeight);
        double rw = bs.PixelWidth * scale;
        double rh = bs.PixelHeight * scale;
        return new WpfRect(margin + (availW - rw) / 2.0, margin + (availH - rh) / 2.0, rw, rh);
    }

    void Step1StageSizeChanged(object sender, SizeChangedEventArgs e) => RedrawStep1Roi();

    void Step1StageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sourcePreview == null) return;
        var pos = e.GetPosition(Step1StageBg);
        var rect = GetImageDisplayRect(Step1StageBg, Step1VideoImage, 10);
        if (!rect.Contains(pos)) return;
        StopSpritePlayback();
        draggingRoi = true;
        roiDragStart = pos;
        Step1StageBg.CaptureMouse();
    }

    void Step1StageMouseMove(object sender, MouseEventArgs e)
    {
        if (!draggingRoi || sourcePreview == null) return;
        var pos = e.GetPosition(Step1StageBg);
        var rect = GetImageDisplayRect(Step1StageBg, Step1VideoImage, 10);
        double x1 = Math.Clamp(roiDragStart.X, rect.Left, rect.Right);
        double y1 = Math.Clamp(roiDragStart.Y, rect.Top, rect.Bottom);
        double x2 = Math.Clamp(pos.X, rect.Left, rect.Right);
        double y2 = Math.Clamp(pos.Y, rect.Top, rect.Bottom);
        double rx = (Math.Min(x1, x2) - rect.Left) / rect.Width;
        double ry = (Math.Min(y1, y2) - rect.Top) / rect.Height;
        double rw = Math.Abs(x2 - x1) / rect.Width;
        double rh = Math.Abs(y2 - y1) / rect.Height;
        spriteRoi = rw >= 0.02 && rh >= 0.02 ? new RectangleF((float)rx, (float)ry, (float)rw, (float)rh) : null;
        RedrawStep1Roi();
    }

    void Step1StageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!draggingRoi) return;
        draggingRoi = false;
        Step1StageBg.ReleaseMouseCapture();
        SpriteClearRoiBtn.Visibility = spriteRoi != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateStep1Summary();
        RedrawStep1Roi();
    }

    void SpriteClearRoi(object sender, RoutedEventArgs e)
    {
        spriteRoi = null;
        SpriteClearRoiBtn.Visibility = Visibility.Collapsed;
        UpdateStep1Summary();
        RedrawStep1Roi();
    }

    void RedrawStep1Roi()
    {
        if (Step1RoiCanvas == null) return;
        Step1RoiCanvas.Children.Clear();
        if (sourcePreview == null || spriteRoi is not RectangleF roi) return;
        var rect = GetImageDisplayRect(Step1StageBg, Step1VideoImage, 10);
        if (rect.Width < 10 || rect.Height < 10) return;

        double rx = rect.Left + roi.X * rect.Width;
        double ry = rect.Top + roi.Y * rect.Height;
        double rw = roi.Width * rect.Width;
        double rh = roi.Height * rect.Height;

        var mask = new System.Windows.Shapes.Path
        {
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(135, 10, 14, 20)),
            Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(rect), new RectangleGeometry(new WpfRect(rx, ry, rw, rh)))
        };
        Step1RoiCanvas.Children.Add(mask);

        var box = new System.Windows.Shapes.Rectangle
        {
            Width = rw,
            Height = rh,
            Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 217, 169)),
            StrokeThickness = 2,
            StrokeDashArray = new DoubleCollection([5, 3])
        };
        Canvas.SetLeft(box, rx);
        Canvas.SetTop(box, ry);
        Step1RoiCanvas.Children.Add(box);

        int pw = (int)Math.Round(roi.Width * sourcePreview.Probe.Width);
        int ph = (int)Math.Round(roi.Height * sourcePreview.Probe.Height);
        var tag = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(220, 22, 163, 128)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Child = new TextBlock { Text = $"{pw} × {ph} px", Foreground = System.Windows.Media.Brushes.White, FontSize = 11 }
        };
        Canvas.SetLeft(tag, rx + 4);
        Canvas.SetTop(tag, Math.Max(4, ry - 22));
        Step1RoiCanvas.Children.Add(tag);
    }

    // 执行抠图并自动进入步骤 ②
    async void SpriteExtractRun(object sender, RoutedEventArgs e)
    {
        if (busy && currentOp != null)
        {
            currentOp.Cancel();
            return;
        }
        if (string.IsNullOrWhiteSpace(spriteVideoPath) && (spritePngPaths == null || spritePngPaths.Length == 0))
        {
            Status.Text = "请先选择或拖入视频（或导入 PNG 序列）。";
            return;
        }

        bool skipCutout = SpriteSkipCutoutCheck.IsChecked == true;
        var model = SelectedSpriteModel;
        if (!skipCutout && !engine.IsDownloaded(model))
        {
            bool ok = await DownloadModelInteractiveAsync(model);
            if (!ok) return;
        }

        double startSec = 0, endSec = 0;
        if (sourcePreview != null && sourcePreview.Frames.Count > 0)
        {
            startSec = sourcePreview.Frames[sourceInIndex].TimeSeconds;
            endSec = sourcePreview.Frames[sourceOutIndex].TimeSeconds + (1.0 / Math.Max(1, sourcePreview.PreviewFps));
        }
        RectangleF? roi = spriteRoi;
        double fpsArg = extractFps;

        StopSpritePlayback();
        SetBusy(true, true, cancellableSprite: true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        currentOp = cts;
        var progress = new Progress<(double Percent, string Text)>(p =>
        {
            BusyBar.IsIndeterminate = p.Percent <= 0;
            BusyBar.Value = p.Percent;
            Status.Text = p.Text;
            UpdateSideInfo();
        });

        try
        {
            List<SpriteFrame> extracted;
            if (!string.IsNullOrWhiteSpace(spriteVideoPath))
            {
                string vp = spriteVideoPath;
                extracted = await CutoutEngine.RunLowPriorityAsync(() =>
                    SpriteSheetEngine.ExtractFromVideo(engine, model, vp, fpsArg, startSec, endSec, skipCutout, 720, roi, progress, cts.Token),
                    cts.Token);
            }
            else
            {
                string[] pngs = spritePngPaths!;
                extracted = await CutoutEngine.RunLowPriorityAsync(() =>
                    SpriteSheetEngine.LoadFromPngFiles(pngs, engine, model, skipCutout, progress, cts.Token),
                    cts.Token);
            }

            ClearSpriteFrames();
            spriteFrames.AddRange(extracted);
            RebuildSpriteTimeline();
            if (spriteFrames.Count > 0)
            {
                spriteCurrentIndex = 0;
                compareSplit = 0.5;
                step2View = Step2ViewMode.Compare;
                UpdateStep2ViewButtons();
                if (extractFps > 0) SpritePlayFpsSlider.Value = Math.Clamp(extractFps, 4, 30);
                SetSpriteStep(2);
                SpriteTogglePlay(this, new RoutedEventArgs());
            }
            Status.Text = $"第 1 步完成（共 {spriteFrames.Count} 帧）：可拖动中间分割线对比边缘、剔除坏帧，满意后进入第 3 步拼图导出。";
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
            UpdateStepperStyles();
        }
    }

    // ==================== 步骤 ②：左右对比、精修、删帧 ====================

    void PickStep2View(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        step2View = b.Tag?.ToString() switch
        {
            "cutout" => Step2ViewMode.Cutout,
            "orig" => Step2ViewMode.Original,
            _ => Step2ViewMode.Compare
        };
        UpdateStep2ViewButtons();
        ShowSpriteFrame(spriteCurrentIndex);
    }

    void TogglePickFootMode(object sender, RoutedEventArgs e)
    {
        pickFootMode = !pickFootMode;
        UpdateFootModeUi();
        RedrawStep2Overlay();
    }

    void ResetCustomFoot(object sender, RoutedEventArgs e)
    {
        customFootNorm = null;
        UpdateFootModeUi();
        RedrawStep2Overlay();
        if (spriteStep == 3) RebuildStep3SheetPreview();
    }

    PointF EffectiveFootNorm()
    {
        if (customFootNorm is PointF cf) return cf;
        if (spriteMetrics == null) return new PointF(0.5f, 0.96f);
        float fy = Math.Clamp((spriteMetrics.FrameHeight - (float)(SpritePadSlider?.Value ?? 12)) / Math.Max(1f, spriteMetrics.FrameHeight), 0.1f, 0.99f);
        return new PointF(0.5f, fy);
    }

    void UpdateFootModeUi()
    {
        if (PickFootModeBtn != null)
        {
            PickFootModeBtn.Background = pickFootMode
                ? (System.Windows.Media.Brush)FindResource("PrimaryBrush")
                : (System.Windows.Media.Brush)FindResource("SoftBrush");
            PickFootModeBtn.Foreground = pickFootMode
                ? System.Windows.Media.Brushes.White
                : (System.Windows.Media.Brush)FindResource("SecondaryBrush");
        }
        if (ResetFootBtn != null)
            ResetFootBtn.Visibility = customFootNorm != null ? Visibility.Visible : Visibility.Collapsed;
        if (Step2FootCoordLabel != null)
        {
            var fn = EffectiveFootNorm();
            if (spriteMetrics != null)
            {
                int fx = Math.Clamp((int)Math.Round(fn.X * spriteMetrics.FrameWidth), 0, spriteMetrics.FrameWidth);
                int fy = Math.Clamp((int)Math.Round(fn.Y * spriteMetrics.FrameHeight), 1, spriteMetrics.FrameHeight);
                Step2FootCoordLabel.Text = customFootNorm != null
                    ? $"已手动标定：({fx}, {fy}) px"
                    : $"自动：({fx}, {fy}) px（可点「标脚底点」微调）";
            }
            else
            {
                Step2FootCoordLabel.Text = "自动居中（可点「标脚底点」微调）";
            }
        }
        UpdateStep2ViewButtons();
    }

    void UpdateStep2ViewButtons()
    {
        if (ViewCompareBtn == null) return;
        StyleSegmentGroup(
            [(ViewCompareBtn, 0), (ViewCutoutBtn, 1), (ViewOrigBtn, 2)],
            (int)step2View);
        if (Step2StageBg != null)
            Step2StageBg.Cursor = pickFootMode
                ? Cursors.Cross
                : step2View == Step2ViewMode.Compare ? Cursors.SizeWE : Cursors.Arrow;
        if (Step2CompareHint != null && Step2CompareHintText != null)
        {
            if (pickFootMode)
            {
                Step2CompareHint.Visibility = Visibility.Visible;
                Step2CompareHintText.Text = "标脚底点模式 · 点击或拖动青色准星到角色脚底落点";
            }
            else if (step2View == Step2ViewMode.Compare)
            {
                Step2CompareHint.Visibility = Visibility.Visible;
                Step2CompareHintText.Text = "拖动中间分割线对比  ← 原画面 | 透明抠图 →";
            }
            else
            {
                Step2CompareHint.Visibility = Visibility.Collapsed;
            }
        }
    }

    void PickStageBg(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int idx))
        {
            step2BgIndex = idx;
            UpdateBgChipButtons();
            Step2StageBg.Background = idx switch
            {
                1 => new SolidColorBrush(System.Windows.Media.Color.FromRgb(42, 46, 54)),
                2 => new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 18, 22)),
                3 => new SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 177, 64)),
                _ => (System.Windows.Media.Brush)FindResource("CheckerBrush")
            };
        }
    }

    void UpdateBgChipButtons()
    {
        if (BgChipChecker == null) return;
        StyleSegmentGroup([(BgChipChecker, 0), (BgChipDark, 1), (BgChipBlack, 2), (BgChipGreen, 3)], step2BgIndex);
    }

    void PickSpriteAlign(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        spriteAlign = b.Tag?.ToString() == "foot"
            ? SpriteAlignMode.BottomCenterPerFrame
            : SpriteAlignMode.PreserveMotionUnion;
        UpdateAlignButtons();
        if (spriteFrames.Count > 0) InvalidateSpritePreview();
    }

    void UpdateAlignButtons()
    {
        if (AlignMotionBtn == null) return;
        StyleSegmentGroup(
            [(AlignMotionBtn, (int)SpriteAlignMode.PreserveMotionUnion), (AlignFootBtn, (int)SpriteAlignMode.BottomCenterPerFrame)],
            (int)spriteAlign);
    }

    void Step2StageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyStep2CompareClip();
        RedrawStep2Overlay();
    }

    void Step2StageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (spriteFrames.Count == 0) return;
        var pos = e.GetPosition(Step2StageBg);
        var rect = GetImageDisplayRect(Step2StageBg, Step2CutoutImage, 14);

        // 标脚底点模式，或在非对比视图直接点到青色脚底准星附近（18px 内）
        var fn = EffectiveFootNorm();
        double fx = rect.Left + fn.X * rect.Width;
        double fy = rect.Top + fn.Y * rect.Height;
        bool hitFoot = double.Hypot(pos.X - fx, pos.Y - fy) <= 18;

        if (pickFootMode || (step2View != Step2ViewMode.Compare && hitFoot))
        {
            if (!rect.Contains(pos) && !hitFoot) return;
            StopSpritePlayback();
            draggingFoot = true;
            Step2StageBg.CaptureMouse();
            UpdateFootFromMouse(pos);
            return;
        }

        if (step2View != Step2ViewMode.Compare) return;
        draggingSplit = true;
        Step2StageBg.CaptureMouse();
        UpdateSplitFromMouse(pos.X);
    }

    void Step2StageMouseMove(object sender, MouseEventArgs e)
    {
        if (draggingFoot)
        {
            UpdateFootFromMouse(e.GetPosition(Step2StageBg));
            return;
        }
        if (!draggingSplit) return;
        UpdateSplitFromMouse(e.GetPosition(Step2StageBg).X);
    }

    void Step2StageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (draggingFoot)
        {
            draggingFoot = false;
            Step2StageBg.ReleaseMouseCapture();
            return;
        }
        if (!draggingSplit) return;
        draggingSplit = false;
        Step2StageBg.ReleaseMouseCapture();
    }

    void UpdateFootFromMouse(WpfPoint pos)
    {
        var rect = GetImageDisplayRect(Step2StageBg, Step2CutoutImage, 14);
        if (rect.Width <= 1 || rect.Height <= 1) return;
        float nx = (float)Math.Clamp((pos.X - rect.Left) / rect.Width, 0.0, 1.0);
        float ny = (float)Math.Clamp((pos.Y - rect.Top) / rect.Height, 0.05, 1.0);
        customFootNorm = new PointF(nx, ny);
        UpdateFootModeUi();
        RedrawStep2Overlay();
    }

    void UpdateSplitFromMouse(double mouseX)
    {
        var rect = GetImageDisplayRect(Step2StageBg, Step2CutoutImage, 14);
        if (rect.Width <= 1) return;
        compareSplit = Math.Clamp((mouseX - rect.Left) / rect.Width, 0.02, 0.98);
        ApplyStep2CompareClip();
        RedrawStep2Overlay();
    }

    void ApplyStep2CompareClip()
    {
        if (Step2OrigImage == null) return;
        if (step2View != Step2ViewMode.Compare)
        {
            Step2OrigImage.Clip = null;
            return;
        }
        double iw = Step2OrigImage.ActualWidth;
        double ih = Step2OrigImage.ActualHeight;
        if (iw <= 1 || ih <= 1) return;
        Step2OrigImage.Clip = new RectangleGeometry(new WpfRect(0, 0, iw * compareSplit, ih));
    }

    void RedrawStep2Overlay()
    {
        if (Step2OverlayCanvas == null) return;
        Step2OverlayCanvas.Children.Clear();
        if (spriteFrames.Count == 0) return;
        var imgRect = GetImageDisplayRect(Step2StageBg, Step2CutoutImage, 14);
        if (imgRect.Width < 10 || imgRect.Height < 10) return;

        if (SpriteGuidesCheck?.IsChecked == true || pickFootMode)
        {
            var fn = EffectiveFootNorm();
            double footPx = imgRect.Left + fn.X * imgRect.Width;
            double footPy = imgRect.Top + fn.Y * imgRect.Height;
            var dash = new DoubleCollection([4, 4]);
            Step2OverlayCanvas.Children.Add(new Line
            {
                X1 = footPx,
                Y1 = imgRect.Top,
                X2 = footPx,
                Y2 = imgRect.Bottom,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(150, 96, 228, 215)),
                StrokeThickness = 1,
                StrokeDashArray = dash
            });
            Step2OverlayCanvas.Children.Add(new Line
            {
                X1 = imgRect.Left,
                Y1 = footPy,
                X2 = imgRect.Right,
                Y2 = footPy,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(190, 255, 196, 61)),
                StrokeThickness = 1.2,
                StrokeDashArray = dash
            });

            // 青色脚底落点准星（与 DollGame 标定器风格一致）
            var footColor = new SolidColorBrush(System.Windows.Media.Color.FromRgb(96, 228, 215));
            var ring = new Ellipse
            {
                Width = 16,
                Height = 16,
                Stroke = footColor,
                StrokeThickness = 2,
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(70, 96, 228, 215))
            };
            Canvas.SetLeft(ring, footPx - 8);
            Canvas.SetTop(ring, footPy - 8);
            Step2OverlayCanvas.Children.Add(ring);
            Step2OverlayCanvas.Children.Add(new Line { X1 = footPx - 12, Y1 = footPy, X2 = footPx + 12, Y2 = footPy, Stroke = footColor, StrokeThickness = 1.5 });
            Step2OverlayCanvas.Children.Add(new Line { X1 = footPx, Y1 = footPy - 12, X2 = footPx, Y2 = footPy + 12, Stroke = footColor, StrokeThickness = 1.5 });
        }

        if (step2View == Step2ViewMode.Compare)
        {
            double splitX = imgRect.Left + imgRect.Width * compareSplit;
            Step2OverlayCanvas.Children.Add(new Line
            {
                X1 = splitX,
                Y1 = imgRect.Top,
                X2 = splitX,
                Y2 = imgRect.Bottom,
                Stroke = System.Windows.Media.Brushes.White,
                StrokeThickness = 2
            });
            var handle = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                Background = (System.Windows.Media.Brush)FindResource("PrimaryBrush"),
                BorderBrush = System.Windows.Media.Brushes.White,
                BorderThickness = new Thickness(1.5),
                Child = new TextBlock
                {
                    Text = "⇄",
                    Foreground = System.Windows.Media.Brushes.White,
                    FontSize = 13,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Canvas.SetLeft(handle, splitX - 14);
            Canvas.SetTop(handle, imgRect.Top + imgRect.Height / 2 - 14);
            Step2OverlayCanvas.Children.Add(handle);
        }
    }

    void RebuildSpriteTimeline()
    {
        SpriteTimelineStrip.Children.Clear();
        spriteThumbCards.Clear();

        for (int i = 0; i < spriteFrames.Count; i++)
        {
            int idx = i;
            var frame = spriteFrames[i];
            using var thumbBmp = MakeThumbnail(frame.RawBitmap, 68, 52);
            var thumbSrc = ToBitmapSource(thumbBmp);

            var img = new System.Windows.Controls.Image
            {
                Source = thumbSrc,
                Width = 68,
                Height = 50,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var imgWrap = new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = (System.Windows.Media.Brush)FindResource("CheckerBrush"),
                ClipToBounds = true,
                Child = img
            };

            var cb = new CheckBox
            {
                IsChecked = frame.Enabled,
                Content = $"#{idx + 1}",
                FontSize = 11,
                Margin = new Thickness(0, 3, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            cb.Click += (_, ev) =>
            {
                ev.Handled = true;
                frame.Enabled = cb.IsChecked == true;
                InvalidateSpritePreview();
                UpdateThumbCardStyles();
            };

            var stack = new StackPanel();
            stack.Children.Add(imgWrap);
            stack.Children.Add(cb);

            var card = new Border
            {
                Width = 78,
                Padding = new Thickness(4),
                Margin = new Thickness(0, 0, 6, 0),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(2),
                Cursor = Cursors.Hand,
                Child = stack,
                Tag = cb
            };
            card.MouseLeftButtonDown += (_, _) =>
            {
                StopSpritePlayback();
                ShowSpriteFrame(idx);
            };

            spriteThumbCards.Add(card);
            SpriteTimelineStrip.Children.Add(card);
        }
        UpdateThumbCardStyles();
    }

    void UpdateThumbCardStyles()
    {
        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var outline = (System.Windows.Media.Brush)FindResource("OutlineBrush");
        var field = (System.Windows.Media.Brush)FindResource("FieldBrush");

        for (int i = 0; i < spriteThumbCards.Count && i < spriteFrames.Count; i++)
        {
            var card = spriteThumbCards[i];
            bool selected = i == spriteCurrentIndex;
            bool enabled = spriteFrames[i].Enabled;
            card.BorderBrush = selected ? accent : outline;
            card.Background = field;
            card.Opacity = enabled ? 1.0 : 0.35;
            if (card.Tag is CheckBox cb && cb.IsChecked != enabled)
                cb.IsChecked = enabled;
        }
        var seq = SpriteSheetEngine.BuildActiveSequence(spriteFrames, spritePingPong);
        int enabledCount = spriteFrames.Count(f => f.Enabled);
        SpriteStripHint.Text = spritePingPong
            ? $"已选 {enabledCount} 帧（往返回收后共 {seq.Count} 帧）"
            : $"已选 {enabledCount} / {spriteFrames.Count} 帧（点击定位，空格播放，← → 步进）";
    }

    BitmapImage GetProcessedPreview(int index)
    {
        if (spritePreviewCache.TryGetValue(index, out var cached)) return cached;
        var opt = CurrentSpriteOptions();
        spriteMetrics ??= SpriteSheetEngine.ComputeMetrics(spriteFrames, opt);
        using var bmp = SpriteSheetEngine.RenderProcessedFrame(spriteFrames[index], opt, spriteMetrics);
        var src = ToBitmapSource(bmp);
        spritePreviewCache[index] = src;
        return src;
    }

    BitmapImage GetAlignedOriginalPreview(int index)
    {
        if (spriteOrigCache.TryGetValue(index, out var cached)) return cached;
        var opt = CurrentSpriteOptions();
        spriteMetrics ??= SpriteSheetEngine.ComputeMetrics(spriteFrames, opt);
        using var bmp = SpriteSheetEngine.RenderOriginalAligned(spriteFrames[index], opt, spriteMetrics);
        var src = ToBitmapSource(bmp);
        spriteOrigCache[index] = src;
        return src;
    }

    void ShowSpriteFrame(int index)
    {
        if (spriteFrames.Count == 0) return;
        spriteCurrentIndex = Math.Clamp(index, 0, spriteFrames.Count - 1);

        if (step2View == Step2ViewMode.Original)
        {
            Step2CutoutImage.Source = GetAlignedOriginalPreview(spriteCurrentIndex);
            Step2OrigImage.Visibility = Visibility.Collapsed;
            Step2OnionImage.Source = null;
        }
        else if (step2View == Step2ViewMode.Compare)
        {
            Step2CutoutImage.Source = GetProcessedPreview(spriteCurrentIndex);
            Step2OrigImage.Source = GetAlignedOriginalPreview(spriteCurrentIndex);
            Step2OrigImage.Visibility = Visibility.Visible;
            Step2OnionImage.Source = null;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, ApplyStep2CompareClip);
        }
        else
        {
            Step2CutoutImage.Source = GetProcessedPreview(spriteCurrentIndex);
            Step2OrigImage.Visibility = Visibility.Collapsed;
            if (SpriteOnionCheck.IsChecked == true && spriteFrames.Count > 1)
            {
                int prevIdx = FindPrevEnabledIndex(spriteCurrentIndex);
                Step2OnionImage.Source = prevIdx >= 0 && prevIdx != spriteCurrentIndex ? GetProcessedPreview(prevIdx) : null;
            }
            else
            {
                Step2OnionImage.Source = null;
            }
        }

        Step2FrameCounter.Text = $"第 {spriteCurrentIndex + 1} / {spriteFrames.Count} 帧" + (spriteFrames[spriteCurrentIndex].Enabled ? "" : "（已剔除）");
        UpdateThumbCardStyles();
        RedrawStep2Overlay();
    }

    int FindPrevEnabledIndex(int from)
    {
        for (int step = 1; step < spriteFrames.Count; step++)
        {
            int i = (from - step + spriteFrames.Count) % spriteFrames.Count;
            if (spriteFrames[i].Enabled) return i;
        }
        return -1;
    }

    void StepSpriteFrame(int delta, bool onlyEnabled)
    {
        if (spriteFrames.Count == 0) return;
        if (!onlyEnabled)
        {
            ShowSpriteFrame((spriteCurrentIndex + delta + spriteFrames.Count) % spriteFrames.Count);
            return;
        }
        for (int step = 1; step <= spriteFrames.Count; step++)
        {
            int next = (spriteCurrentIndex + delta * step + spriteFrames.Count * 2) % spriteFrames.Count;
            if (spriteFrames[next].Enabled)
            {
                ShowSpriteFrame(next);
                return;
            }
        }
    }

    void SpriteTogglePlay(object sender, RoutedEventArgs e)
    {
        if (spriteStep == 1)
        {
            if (sourcePreview == null || sourcePreview.Frames.Count == 0) return;
        }
        else if (spriteStep == 2)
        {
            if (spriteFrames.Count == 0 || spriteFrames.All(f => !f.Enabled)) return;
        }
        else return;

        if (spritePlaying)
        {
            StopSpritePlayback();
            return;
        }
        spritePlaying = true;
        if (spriteStep == 1) Step1PlayBtn.Content = "⏸ 暂停";
        if (spriteStep == 2) Step2PlayBtn.Content = "⏸ 暂停";
        spritePlayTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, SpritePlayFpsSlider.Value));
        spritePlayTimer.Start();
    }

    void SpritePrevFrame(object sender, RoutedEventArgs e)
    {
        StopSpritePlayback();
        if (spriteStep == 1) StepSourceFrame(-1, loopInRange: false);
        else if (spriteStep == 2) StepSpriteFrame(-1, onlyEnabled: false);
    }

    void SpriteNextFrame(object sender, RoutedEventArgs e)
    {
        StopSpritePlayback();
        if (spriteStep == 1) StepSourceFrame(1, loopInRange: false);
        else if (spriteStep == 2) StepSpriteFrame(1, onlyEnabled: false);
    }

    void SpritePlayFpsChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SpritePlayFpsLabel == null) return;
        int fps = (int)Math.Round(e.NewValue);
        SpritePlayFpsLabel.Text = $"{fps} FPS";
        spritePlayTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, fps));
    }

    void SpritePreviewOptionChanged(object sender, RoutedEventArgs e)
    {
        if (spriteStep == 2 && spriteFrames.Count > 0) ShowSpriteFrame(spriteCurrentIndex);
    }

    void SpritePingPongChanged(object sender, RoutedEventArgs e)
    {
        spritePingPong = SpritePingPongCheck.IsChecked == true;
        UpdateThumbCardStyles();
        if (spriteStep == 3) RebuildStep3SheetPreview();
    }

    void SpriteThinHalf(object sender, RoutedEventArgs e)
    {
        if (spriteFrames.Count < 2) return;
        int seen = 0;
        for (int i = 0; i < spriteFrames.Count; i++)
        {
            if (!spriteFrames[i].Enabled) continue;
            if (seen % 2 == 1) spriteFrames[i].Enabled = false;
            seen++;
        }
        InvalidateSpritePreview();
        UpdateThumbCardStyles();
    }

    void SpriteSelectAll(object sender, RoutedEventArgs e)
    {
        if (spriteFrames.Count == 0) return;
        foreach (var f in spriteFrames) f.Enabled = true;
        InvalidateSpritePreview();
        UpdateThumbCardStyles();
    }

    // ==================== 步骤 ③：整张雪碧图实时预览与导出 ====================

    void PickGridCols(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int cols))
        {
            gridCols = cols;
            UpdateColsButtons();
            if (spriteStep == 3) RebuildStep3SheetPreview();
        }
    }

    void UpdateColsButtons()
    {
        if (ColsBtnAuto == null) return;
        StyleSegmentGroup([(ColsBtnAuto, 0), (ColsBtn4, 4), (ColsBtn5, 5), (ColsBtn6, 6), (ColsBtn8, 8)], gridCols);
    }

    void RebuildStep3SheetPreview()
    {
        if (spriteFrames.Count == 0) return;
        var opt = CurrentSpriteOptions();
        var seq = SpriteSheetEngine.BuildActiveSequence(spriteFrames, spritePingPong);
        if (seq.Count == 0) return;
        spriteMetrics = SpriteSheetEngine.ComputeMetrics(seq, opt);

        using var sheetBmp = SpriteSheetEngine.RenderSheetPreview(seq, opt, spriteMetrics, 1100);
        Step3SheetPreviewImage.Source = ToBitmapSource(sheetBmp);

        var (cols, rows, sw, sh) = SpriteSheetEngine.ComputeSheetGrid(seq.Count, opt.Columns, spriteMetrics.FrameWidth, spriteMetrics.FrameHeight);
        Step3SheetHeaderMeta.Text = $"{cols} 列 × {rows} 行 · 共 {seq.Count} 帧 · 单帧 {spriteMetrics.FrameWidth}×{spriteMetrics.FrameHeight}";
        Step3MiniMeta.Text = $"循环预览 · {opt.PlaybackFps} FPS";

        bool over = sw > 4096 || sh > 4096;
        if (over)
        {
            SpriteSheetSizeLabel.Text = $"⚠ 整图尺寸：{sw} × {sh} px\n超出 4096 WebGL 纹理上限！建议改用 ≤512px、调列数或返回抽帧。";
            SpriteSheetSizeLabel.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 169, 77));
        }
        else
        {
            SpriteSheetSizeLabel.Text = $"✓ 单帧：{spriteMetrics.FrameWidth} × {spriteMetrics.FrameHeight} px\n✓ 整图：{sw} × {sh} px（{cols}×{rows} 网格 · ≤4096 安全）";
            SpriteSheetSizeLabel.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(81, 207, 162));
        }
    }

    void TickStep3MiniLoop()
    {
        var seq = SpriteSheetEngine.BuildActiveSequence(spriteFrames, spritePingPong);
        if (seq.Count == 0) return;
        var frame = seq[step3LoopPos % seq.Count];
        step3LoopPos = (step3LoopPos + 1) % seq.Count;
        Step3MiniLoopImage.Source = GetProcessedPreview(frame.Index);
    }

    void ApplyInferredActionPreset(string stem)
    {
        string lower = stem.ToLowerInvariant();
        int idx = lower.Contains("待机") || lower.Contains("idle") ? 0
            : lower.Contains("跑") || lower.Contains("走") || lower.Contains("run") || lower.Contains("walk") ? 1
            : lower.Contains("攻") || lower.Contains("砍") || lower.Contains("attack") ? 2
            : lower.Contains("技") || lower.Contains("施法") || lower.Contains("skill") ? 3
            : lower.Contains("受击") || lower.Contains("hit") ? 4
            : lower.Contains("胜") || lower.Contains("victory") ? 5
            : lower.Contains("倒") || lower.Contains("死") || lower.Contains("defeat") ? 6
            : 7;

        if (SpriteActionPresetPicker != null)
            SpriteActionPresetPicker.SelectedIndex = idx;
        if (idx < DollGameActionPresets.Length)
        {
            var p = DollGameActionPresets[idx];
            if (SpriteAnimKeyBox != null) SpriteAnimKeyBox.Text = p.Key;
            if (SpriteLoopCheck != null) SpriteLoopCheck.IsChecked = p.Loop;
        }
        else if (SpriteAnimKeyBox != null)
        {
            SpriteAnimKeyBox.Text = SpriteSheetEngine.SanitizeKey(stem);
        }
    }

    void SpriteActionPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpriteActionPresetPicker == null || SpriteAnimKeyBox == null || SpriteLoopCheck == null) return;
        int idx = SpriteActionPresetPicker.SelectedIndex;
        if (idx >= 0 && idx < DollGameActionPresets.Length)
        {
            var p = DollGameActionPresets[idx];
            SpriteAnimKeyBox.Text = p.Key;
            SpriteLoopCheck.IsChecked = p.Loop;
        }
    }

    void SpriteProcessParamChanged(object sender, EventArgs e)
    {
        if (SpritePadLabel != null) SpritePadLabel.Text = $"{(int)Math.Round(SpritePadSlider.Value)}px";
        if (SpriteAlphaLabel != null) SpriteAlphaLabel.Text = $"{(int)Math.Round(SpriteAlphaSlider.Value)}";
        if (SpriteErodeLabel != null) SpriteErodeLabel.Text = $"{(int)Math.Round(SpriteErodeSlider.Value)}px";
        if (spriteFrames.Count > 0) InvalidateSpritePreview();
    }

    void InvalidateSpritePreview()
    {
        spritePreviewCache.Clear();
        spriteOrigCache.Clear();
        if (spriteFrames.Count == 0) return;
        var opt = CurrentSpriteOptions();
        var seq = SpriteSheetEngine.BuildActiveSequence(spriteFrames, spritePingPong);
        spriteMetrics = SpriteSheetEngine.ComputeMetrics(seq.Count > 0 ? seq : spriteFrames, opt);
        UpdateFootModeUi();
        if (spriteStep == 2 && spriteCurrentIndex >= 0 && spriteCurrentIndex < spriteFrames.Count)
            ShowSpriteFrame(spriteCurrentIndex);
        else if (spriteStep == 3)
            RebuildStep3SheetPreview();
    }

    SpriteProcessOptions CurrentSpriteOptions()
    {
        (int fixedW, int fixedH, int maxEdge) = (SpriteCanvasPicker?.SelectedIndex ?? 0) switch
        {
            0 => (0, 0, 768),
            1 => (0, 0, 512),
            2 => (0, 0, 0),
            3 => (672, 448, 0),
            4 => (800, 576, 0),
            5 => (512, 512, 0),
            _ => (0, 0, 768)
        };
        int presetIdx = SpriteActionPresetPicker?.SelectedIndex ?? -1;
        string actionLabel = presetIdx >= 0 && presetIdx < DollGameActionPresets.Length
            ? DollGameActionPresets[presetIdx].Label
            : (SpriteAnimKeyBox?.Text ?? "idle");

        return new SpriteProcessOptions(
            FixedWidth: fixedW,
            FixedHeight: fixedH,
            MaxEdge: maxEdge,
            AlignMode: spriteAlign,
            Padding: (int)Math.Round(SpritePadSlider?.Value ?? 12),
            AlphaThreshold: (byte)Math.Clamp((int)Math.Round(SpriteAlphaSlider?.Value ?? 12), 0, 255),
            Defringe: SpriteDefringeCheck?.IsChecked == true,
            Columns: gridCols,
            AnimKey: SpriteAnimKeyBox?.Text ?? "idle",
            ActionLabel: actionLabel,
            Loop: SpriteLoopCheck?.IsChecked == true,
            PlaybackFps: (int)Math.Round(SpritePlayFpsSlider?.Value ?? 12),
            CustomFootNormalized: customFootNorm,
            ErodePixels: (int)Math.Round(SpriteErodeSlider?.Value ?? 1));
    }

    async void SpriteExportDollGame(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (spriteFrames.Count == 0 || spriteFrames.All(f => !f.Enabled))
        {
            Status.Text = "请先抠图并至少保留 1 帧。";
            return;
        }
        string? outDir = PickExportFolder("选择 DollGame 角色动作输出目录（如 public\\assets\\characters\\combat\\角色名）");
        if (string.IsNullOrWhiteSpace(outDir)) return;

        var opt = CurrentSpriteOptions();
        bool pp = spritePingPong;
        StopSpritePlayback();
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
            var res = await CutoutEngine.RunLowPriorityAsync(() =>
                SpriteSheetEngine.ExportDollGameAction(spriteFrames, opt, outDir, progress, cts.Token, pp), cts.Token);
            string warn = res.SheetWidth > 4096 || res.SheetHeight > 4096 ? "（注意：整图超过 4096，建议缩减尺寸或抽帧）" : "";
            Status.Text = $"已导出 DollGame 动作「{res.ActionKey}」：{System.IO.Path.GetFileName(res.SheetPath)} + combat-actions.json（单帧 {res.FrameWidth}×{res.FrameHeight}，整图 {res.SheetWidth}×{res.SheetHeight}，{res.FrameCount} 帧）{warn}";
            try
            {
                Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                { UseShellExecute = false, ArgumentList = { "/select,", res.SheetPath } });
            }
            catch { }
        }
        catch (Exception ex)
        {
            Status.Text = "导出 DollGame 图集失败：" + ex.Message;
        }
        finally
        {
            currentOp = null;
            SetBusy(false, false);
        }
    }

    async void SpriteExportPhaser(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (spriteFrames.Count == 0 || spriteFrames.All(f => !f.Enabled))
        {
            Status.Text = "请先抠图并至少保留 1 帧。";
            return;
        }
        string? outDir = PickExportFolder("选择 Phaser 雪碧图导出目录");
        if (string.IsNullOrWhiteSpace(outDir)) return;

        var opt = CurrentSpriteOptions();
        bool pp = spritePingPong;
        StopSpritePlayback();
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
            var res = await CutoutEngine.RunLowPriorityAsync(() =>
                SpriteSheetEngine.ExportPhaserAtlas(spriteFrames, opt, outDir, progress, cts.Token, pp), cts.Token);
            Status.Text = $"已导出 Phaser 3 图集：{System.IO.Path.GetFileName(res.SheetPath)} + {System.IO.Path.GetFileName(res.JsonPath)}（{res.FrameCount} 帧，单帧 {res.FrameWidth}×{res.FrameHeight}）。";
            try
            {
                Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                { UseShellExecute = false, ArgumentList = { "/select,", res.SheetPath } });
            }
            catch { }
        }
        catch (Exception ex)
        {
            Status.Text = "导出 Phaser 雪碧图失败：" + ex.Message;
        }
        finally
        {
            currentOp = null;
            SetBusy(false, false);
        }
    }

    async void SpriteExportPngs(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (spriteFrames.Count == 0 || spriteFrames.All(f => !f.Enabled))
        {
            Status.Text = "请先抠图并至少保留 1 帧。";
            return;
        }
        string? outDir = PickExportFolder("选择 PNG 序列帧导出目录");
        if (string.IsNullOrWhiteSpace(outDir)) return;

        var opt = CurrentSpriteOptions();
        bool pp = spritePingPong;
        StopSpritePlayback();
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
            int count = await CutoutEngine.RunLowPriorityAsync(() =>
                SpriteSheetEngine.ExportPngSequence(spriteFrames, opt, outDir, progress, cts.Token, pp), cts.Token);
            Status.Text = $"已导出 {count} 张透明 PNG 序列帧到：{outDir}";
            try { Process.Start(new ProcessStartInfo(outDir) { UseShellExecute = true }); } catch { }
        }
        catch (Exception ex)
        {
            Status.Text = "导出 PNG 序列帧失败：" + ex.Message;
        }
        finally
        {
            currentOp = null;
            SetBusy(false, false);
        }
    }

    void SpriteCopyPhaserCode(object sender, RoutedEventArgs e)
    {
        var opt = CurrentSpriteOptions();
        var seq = SpriteSheetEngine.BuildActiveSequence(spriteFrames, spritePingPong);
        int count = Math.Max(1, seq.Count);
        var metrics = spriteMetrics ?? SpriteSheetEngine.ComputeMetrics(seq.Count > 0 ? seq : spriteFrames, opt);
        string code = SpriteSheetEngine.BuildPhaserSnippet(
            opt.AnimKey,
            count,
            opt.PlaybackFps,
            metrics.FrameWidth,
            metrics.FrameHeight,
            opt.AlignMode == SpriteAlignMode.BottomCenterPerFrame,
            opt.CustomFootNormalized);
        try
        {
            Clipboard.SetText(code);
            Status.Text = $"已复制 Phaser 3 加载代码（key: {SpriteSheetEngine.SanitizeKey(opt.AnimKey)}，{count} 帧，{opt.PlaybackFps} FPS）。";
        }
        catch
        {
            Status.Text = "剪贴板繁忙，请重试。";
        }
    }

    void StyleSegmentGroup((Button Btn, int Val)[] items, int activeVal)
    {
        var activeBg = (System.Windows.Media.Brush)FindResource("PrimaryBrush");
        var normalBg = (System.Windows.Media.Brush)FindResource("SoftBrush");
        var activeFg = System.Windows.Media.Brushes.White;
        var normalFg = (System.Windows.Media.Brush)FindResource("SecondaryBrush");

        foreach (var (btn, val) in items)
        {
            bool on = val == activeVal;
            btn.Background = on ? activeBg : normalBg;
            btn.Foreground = on ? activeFg : normalFg;
        }
    }

    string? PickExportFolder(string title)
    {
        string initial = !string.IsNullOrWhiteSpace(spriteVideoPath)
            ? System.IO.Path.GetDirectoryName(spriteVideoPath) ?? ""
            : spritePngPaths is { Length: > 0 }
                ? System.IO.Path.GetDirectoryName(spritePngPaths[0]) ?? ""
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = title,
            UseDescriptionForTitle = true,
            InitialDirectory = initial
        };
        return dlg.ShowDialog() == Forms.DialogResult.OK ? dlg.SelectedPath : null;
    }

    static Bitmap MakeThumbnail(Bitmap src, int maxW, int maxH)
    {
        double scale = Math.Min(maxW / (double)src.Width, maxH / (double)src.Height);
        int w = Math.Max(1, (int)Math.Round(src.Width * scale));
        int h = Math.Max(1, (int)Math.Round(src.Height * scale));
        var dst = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.DrawImage(src, 0, 0, w, h);
        return dst;
    }
}
