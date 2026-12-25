using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using WpfRect = System.Windows.Rect;

namespace FlyBox;

public partial class CutoutWindow
{
    enum UpscaleViewMode { Compare, Result, Original }

    Bitmap? upscaleSourceBitmap;
    Bitmap? upscaleResultBitmap;
    string? upscaleFileName;
    UpscaleViewMode upscaleView = UpscaleViewMode.Original;
    double upscaleSplit = 0.5;
    bool draggingUpscaleSplit;
    double upscaleZoom = 1.0;
    double upscalePanX;
    double upscalePanY;
    bool panningUpscale;
    System.Windows.Point upscalePanStart;
    double upscalePanOriginX;
    double upscalePanOriginY;

    CutoutModelSpec SelectedUpscaleModel =>
        CutoutEngine.UpscaleModels[Math.Clamp(UpscaleModelPicker.SelectedIndex, 0, CutoutEngine.UpscaleModels.Length - 1)];

    void InitUpscaleStudio()
    {
        UpdateUpscaleViewButtons();
        UpdateUpscaleRunLabel();
    }

    void DisposeUpscaleBitmaps()
    {
        upscaleSourceBitmap?.Dispose();
        upscaleSourceBitmap = null;
        upscaleResultBitmap?.Dispose();
        upscaleResultBitmap = null;
    }

    void UpscaleModelChanged(object sender, SelectionChangedEventArgs e) => UpdateUpscaleRunLabel();

    void UpdateUpscaleRunLabel()
    {
        if (UpscaleRunBtn == null || busy) return;
        var m = SelectedUpscaleModel;
        UpscaleRunBtn.Content = engine.IsDownloaded(m) ? "✨ 开始超分" : $"下载并超分 ({m.SizeHint})";
    }

    void RefreshUpscaleVisuals()
    {
        ClampUpscalePan();
        ApplyUpscaleTransform();
        ApplyUpscaleCompareClip();
        RedrawUpscaleOverlay();
    }

    void UpscaleBgChanged(object sender, SelectionChangedEventArgs e)
    {
        if (UpscaleStageBg == null) return;
        UpscaleStageBg.Background = PickPreviewBrush(UpscaleBgPicker.SelectedIndex);
    }

    void PickUpscaleView(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        upscaleView = b.Tag?.ToString() switch
        {
            "result" => UpscaleViewMode.Result,
            "orig" => UpscaleViewMode.Original,
            _ => UpscaleViewMode.Compare
        };
        if (upscaleView != UpscaleViewMode.Original && upscaleResultBitmap == null)
            upscaleView = UpscaleViewMode.Original;
        ApplyUpscaleView();
    }

    void UpdateUpscaleViewButtons()
    {
        if (UpscaleViewCompareBtn == null) return;
        bool hasRes = upscaleResultBitmap != null;
        UpscaleViewCompareBtn.IsEnabled = hasRes;
        UpscaleViewResultBtn.IsEnabled = hasRes;
        StyleSegmentGroup(
            [(UpscaleViewCompareBtn, 0), (UpscaleViewResultBtn, 1), (UpscaleViewOrigBtn, 2)],
            (int)upscaleView);
        if (UpscaleStageBg != null)
            UpscaleStageBg.Cursor = upscaleZoom > 1.001
                ? Cursors.Hand
                : (upscaleView == UpscaleViewMode.Compare && hasRes ? Cursors.SizeWE : Cursors.Arrow);
        if (UpscaleCompareHint != null)
            UpscaleCompareHint.Visibility = upscaleView == UpscaleViewMode.Compare && hasRes ? Visibility.Visible : Visibility.Collapsed;
        if (UpscaleZoomBar != null)
            UpscaleZoomBar.Visibility = upscaleSourceBitmap != null ? Visibility.Visible : Visibility.Collapsed;
    }

    void ApplyUpscaleView()
    {
        if (upscaleView == UpscaleViewMode.Original)
        {
            UpscaleResultImage.Source = upscaleSourceBitmap != null ? ToBitmapSource(upscaleSourceBitmap) : null;
            UpscaleOrigImage.Visibility = Visibility.Collapsed;
        }
        else if (upscaleView == UpscaleViewMode.Result && upscaleResultBitmap != null)
        {
            UpscaleResultImage.Source = ToBitmapSource(upscaleResultBitmap);
            UpscaleOrigImage.Visibility = Visibility.Collapsed;
        }
        else if (upscaleResultBitmap != null && upscaleSourceBitmap != null)
        {
            UpscaleResultImage.Source = ToBitmapSource(upscaleResultBitmap);
            UpscaleOrigImage.Source = ToBitmapSource(upscaleSourceBitmap);
            UpscaleOrigImage.Visibility = Visibility.Visible;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                ApplyUpscaleCompareClip();
                RedrawUpscaleOverlay();
            });
        }
        UpdateUpscaleViewButtons();
        RedrawUpscaleOverlay();
    }

    void SetUpscaleSourceBitmap(Bitmap bmp, string name)
    {
        upscaleSourceBitmap?.Dispose();
        upscaleResultBitmap?.Dispose();
        upscaleSourceBitmap = bmp;
        upscaleResultBitmap = null;
        upscaleFileName = name;
        upscaleView = UpscaleViewMode.Original;
        ResetUpscaleZoom();
        UpscaleDropHint.Visibility = Visibility.Collapsed;
        UpscaleCopyBtn.IsEnabled = UpscaleSaveBtn.IsEnabled = SendUpscaleToCutoutBtn.IsEnabled = false;
        UpscaleMeta.Text = $"原图 {bmp.Width} × {bmp.Height}，点击右上角「开始超分」。";
        ApplyUpscaleView();
    }

    void UpscalePickFile(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要超分放大的图片",
            Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true) LoadUpscaleFromFile(dlg.FileName);
    }

    void LoadUpscaleFromFile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var temp = new Bitmap(fs);
            SetUpscaleSourceBitmap(new Bitmap(temp), System.IO.Path.GetFileNameWithoutExtension(path));
            Status.Text = $"已载入超分图片：{System.IO.Path.GetFileName(path)}（{upscaleSourceBitmap!.Width} × {upscaleSourceBitmap.Height}）。";
            UpscaleTab.IsChecked = true;
        }
        catch { Status.Text = "无法读取该图片，请确认格式为 PNG / JPG / WebP / BMP。"; }
    }

    void UpscalePasteImage(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                if (files.Count > 0 && files[0] is string path && File.Exists(path))
                {
                    LoadUpscaleFromFile(path);
                    return;
                }
            }
            if (Forms.Clipboard.ContainsImage() && Forms.Clipboard.GetImage() is System.Drawing.Image img)
            {
                using (img)
                {
                    SetUpscaleSourceBitmap(new Bitmap(img), "clipboard");
                    Status.Text = $"已从剪贴板载入图片（{upscaleSourceBitmap!.Width} × {upscaleSourceBitmap.Height}）。";
                }
                return;
            }
            Status.Text = "剪贴板里没有图片，请先截图或复制图片文件。";
        }
        catch { Status.Text = "读取剪贴板图片失败，请重试。"; }
    }

    void SendCutoutToUpscale(object sender, RoutedEventArgs e)
    {
        if (resultBitmap == null) return;
        SetUpscaleSourceBitmap(new Bitmap(resultBitmap), (sourceFileName ?? "FlyBox") + "-cutout");
        UpscaleTab.IsChecked = true;
        Status.Text = "已将透明抠图结果送入「高清超分」，点击「开始超分」即可保留透明通道放大。";
    }

    void SendUpscaleToCutout(object sender, RoutedEventArgs e)
    {
        if (upscaleResultBitmap == null) return;
        SetSourceBitmap(new Bitmap(upscaleResultBitmap), (upscaleFileName ?? "FlyBox") + "-upscaled");
        WorkTab.IsChecked = true;
        Status.Text = "已将高清超分结果送入「图片抠图」。";
    }

    async void RunUpscale(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (upscaleSourceBitmap == null) { Status.Text = "请先拖入、选择或粘贴一张图片。"; return; }

        var model = SelectedUpscaleModel;
        if (!engine.IsDownloaded(model))
        {
            bool ok = await DownloadModelInteractiveAsync(model);
            if (!ok) return;
        }

        int targetOutScale = UpscaleOutScalePicker.SelectedIndex == 1 ? 2 : 0;
        SetBusy(true, true);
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
            using var clone = new Bitmap(upscaleSourceBitmap);
            int inW = clone.Width, inH = clone.Height;
            var (upscaled, provider, ms) = await CutoutEngine.RunLowPriorityAsync(
                () => UpscaleEngine.Upscale(engine, clone, model, targetOutScale, cts.Token, progress),
                cts.Token);

            upscaleResultBitmap?.Dispose();
            upscaleResultBitmap = upscaled;
            upscaleSplit = 0.5;
            upscaleView = UpscaleViewMode.Compare;
            UpscaleCopyBtn.IsEnabled = UpscaleSaveBtn.IsEnabled = SendUpscaleToCutoutBtn.IsEnabled = true;
            UpscaleMeta.Text = $"{inW}×{inH} → {upscaled.Width}×{upscaled.Height} · {model.Name} · {provider} · {ms / 1000.0:0.00}s";
            ApplyUpscaleView();
            Status.Text = $"超分完成（{inW}×{inH} → {upscaled.Width}×{upscaled.Height}，耗时 {ms / 1000.0:0.00} 秒，{provider}），拖动中间分割线可对比清晰度。";
        }
        catch (OperationCanceledException)
        {
            Status.Text = "已取消超分。";
        }
        catch (Exception ex)
        {
            Status.Text = "超分失败：" + ex.Message;
        }
        finally
        {
            currentOp = null;
            SetBusy(false, false);
            RefreshModelCards();
            if (!IsVisible && engine.HasLoadedSession) idleUnloadTimer.Start();
        }
    }

    void UpscaleStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ClampUpscalePan();
        ApplyUpscaleTransform();
        ApplyUpscaleCompareClip();
        RedrawUpscaleOverlay();
    }

    void UpscaleStageMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (upscaleSourceBitmap == null) return;
        double factor = e.Delta > 0 ? 1.25 : (1.0 / 1.25);
        var pos = e.GetPosition(UpscaleStageBg);
        SetUpscaleZoom(upscaleZoom * factor, pos.X, pos.Y);
        e.Handled = true;
    }

    void UpscaleZoomIn(object sender, RoutedEventArgs e) =>
        SetUpscaleZoom(upscaleZoom * 1.35, UpscaleStageBg.ActualWidth / 2, UpscaleStageBg.ActualHeight / 2);

    void UpscaleZoomOut(object sender, RoutedEventArgs e) =>
        SetUpscaleZoom(upscaleZoom / 1.35, UpscaleStageBg.ActualWidth / 2, UpscaleStageBg.ActualHeight / 2);

    void UpscaleZoomReset(object sender, RoutedEventArgs e) => ResetUpscaleZoom();

    void UpscaleZoomActual(object sender, RoutedEventArgs e)
    {
        if (UpscaleResultImage.Source is not BitmapSource bs) return;
        var baseRect = GetImageDisplayRect(UpscaleStageBg, UpscaleResultImage, 10);
        if (baseRect.Width <= 1) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double target = Math.Max(1.0, (bs.PixelWidth / dpi) / baseRect.Width);
        SetUpscaleZoom(target, UpscaleStageBg.ActualWidth / 2, UpscaleStageBg.ActualHeight / 2);
    }

    void ResetUpscaleZoom()
    {
        upscaleZoom = 1.0;
        upscalePanX = 0;
        upscalePanY = 0;
        ApplyUpscaleTransform();
        ApplyUpscaleCompareClip();
        RedrawUpscaleOverlay();
        UpdateUpscaleViewButtons();
    }

    void SetUpscaleZoom(double targetZoom, double anchorX, double anchorY)
    {
        if (upscaleSourceBitmap == null) return;
        double newZoom = Math.Clamp(targetZoom, 1.0, 20.0);
        if (newZoom <= 1.02)
        {
            ResetUpscaleZoom();
            return;
        }
        double ratio = newZoom / upscaleZoom;
        upscalePanX = anchorX - (anchorX - upscalePanX) * ratio;
        upscalePanY = anchorY - (anchorY - upscalePanY) * ratio;
        upscaleZoom = newZoom;
        ClampUpscalePan();
        KeepUpscaleSplitVisible();
        ApplyUpscaleTransform();
        ApplyUpscaleCompareClip();
        RedrawUpscaleOverlay();
        UpdateUpscaleViewButtons();
    }

    void ClampUpscalePan()
    {
        if (UpscaleStageBg == null) return;
        if (upscaleZoom <= 1.001)
        {
            upscaleZoom = 1.0;
            upscalePanX = 0;
            upscalePanY = 0;
            return;
        }
        double w = UpscaleStageBg.ActualWidth;
        double h = UpscaleStageBg.ActualHeight;
        if (w <= 1 || h <= 1) return;
        upscalePanX = Math.Clamp(upscalePanX, w * (1.0 - upscaleZoom), 0);
        upscalePanY = Math.Clamp(upscalePanY, h * (1.0 - upscaleZoom), 0);
    }

    void ApplyUpscaleTransform()
    {
        if (UpscaleScaleTf == null || UpscalePanTf == null) return;
        UpscaleScaleTf.ScaleX = upscaleZoom;
        UpscaleScaleTf.ScaleY = upscaleZoom;
        UpscalePanTf.X = upscalePanX;
        UpscalePanTf.Y = upscalePanY;
        if (UpscaleZoomLabel != null)
            UpscaleZoomLabel.Content = $"{Math.Round(upscaleZoom * 100)}%";
        // 超过 1:1 原始像素倍率时切换最近邻，看清每个真实像素而不被二次模糊
        if (UpscaleResultImage.Source is BitmapSource bs)
        {
            var baseRect = GetImageDisplayRect(UpscaleStageBg, UpscaleResultImage, 10);
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            double native1to1 = baseRect.Width > 1 ? (bs.PixelWidth / dpi) / baseRect.Width : 1.0;
            RenderOptions.SetBitmapScalingMode(
                UpscaleResultImage,
                upscaleZoom > native1to1 * 1.15 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
        }
    }

    double GetUpscaleSplitStageX()
    {
        var rect = GetImageDisplayRect(UpscaleStageBg, UpscaleResultImage, 10);
        return (rect.Left + rect.Width * upscaleSplit) * upscaleZoom + upscalePanX;
    }

    void KeepUpscaleSplitVisible()
    {
        if (upscaleView != UpscaleViewMode.Compare || upscaleResultBitmap == null) return;
        double stageW = UpscaleStageBg.ActualWidth;
        if (stageW <= 60) return;
        var rect = GetImageDisplayRect(UpscaleStageBg, UpscaleResultImage, 10);
        if (rect.Width <= 1) return;
        double dispLeft = rect.Left * upscaleZoom + upscalePanX;
        double dispRight = rect.Right * upscaleZoom + upscalePanX;
        double minX = Math.Max(dispLeft + 8, 28);
        double maxX = Math.Min(dispRight - 8, stageW - 28);
        if (minX >= maxX) return;
        double splitX = (rect.Left + rect.Width * upscaleSplit) * upscaleZoom + upscalePanX;
        if (splitX < minX || splitX > maxX)
        {
            double clamped = Math.Clamp(splitX, minX, maxX);
            double unscaledX = (clamped - upscalePanX) / upscaleZoom;
            upscaleSplit = Math.Clamp((unscaledX - rect.Left) / rect.Width, 0.01, 0.99);
        }
    }

    void UpscaleStageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (upscaleSourceBitmap == null) return;
        if (e.ClickCount == 2)
        {
            ResetUpscaleZoom();
            return;
        }
        var pos = e.GetPosition(UpscaleStageBg);
        bool canSplit = upscaleView == UpscaleViewMode.Compare && upscaleResultBitmap != null;
        bool nearSplit = canSplit && (upscaleZoom <= 1.001 || Math.Abs(pos.X - GetUpscaleSplitStageX()) <= 22);
        if (nearSplit)
        {
            draggingUpscaleSplit = true;
            UpscaleStageBg.CaptureMouse();
            UpdateUpscaleSplitFromMouse(pos.X);
        }
        else if (upscaleZoom > 1.001)
        {
            StartUpscalePan(pos);
        }
    }

    void UpscaleStagePanDown(object sender, MouseButtonEventArgs e)
    {
        if (upscaleSourceBitmap == null || upscaleZoom <= 1.001) return;
        StartUpscalePan(e.GetPosition(UpscaleStageBg));
        e.Handled = true;
    }

    void UpscaleStagePanUp(object sender, MouseButtonEventArgs e)
    {
        if (!panningUpscale) return;
        EndUpscalePan();
        e.Handled = true;
    }

    void UpscaleStageMiddleDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || upscaleSourceBitmap == null || upscaleZoom <= 1.001) return;
        StartUpscalePan(e.GetPosition(UpscaleStageBg));
        e.Handled = true;
    }

    void UpscaleStageMiddleUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || !panningUpscale) return;
        EndUpscalePan();
        e.Handled = true;
    }

    void StartUpscalePan(System.Windows.Point pos)
    {
        panningUpscale = true;
        upscalePanStart = pos;
        upscalePanOriginX = upscalePanX;
        upscalePanOriginY = upscalePanY;
        UpscaleStageBg.CaptureMouse();
        UpscaleStageBg.Cursor = Cursors.ScrollAll;
    }

    void EndUpscalePan()
    {
        panningUpscale = false;
        UpscaleStageBg.ReleaseMouseCapture();
        UpdateUpscaleViewButtons();
    }

    void UpscaleStageMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(UpscaleStageBg);
        if (draggingUpscaleSplit)
        {
            UpdateUpscaleSplitFromMouse(pos.X);
            return;
        }
        if (panningUpscale)
        {
            upscalePanX = upscalePanOriginX + (pos.X - upscalePanStart.X);
            upscalePanY = upscalePanOriginY + (pos.Y - upscalePanStart.Y);
            ClampUpscalePan();
            KeepUpscaleSplitVisible();
            ApplyUpscaleTransform();
            ApplyUpscaleCompareClip();
            RedrawUpscaleOverlay();
            return;
        }
        if (upscaleSourceBitmap == null) return;
        bool canSplit = upscaleView == UpscaleViewMode.Compare && upscaleResultBitmap != null;
        if (canSplit && (upscaleZoom <= 1.001 || Math.Abs(pos.X - GetUpscaleSplitStageX()) <= 22))
            UpscaleStageBg.Cursor = Cursors.SizeWE;
        else if (upscaleZoom > 1.001)
            UpscaleStageBg.Cursor = Cursors.Hand;
        else
            UpscaleStageBg.Cursor = Cursors.Arrow;
    }

    void UpscaleStageMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (draggingUpscaleSplit)
        {
            draggingUpscaleSplit = false;
            UpscaleStageBg.ReleaseMouseCapture();
        }
        if (panningUpscale)
            EndUpscalePan();
    }

    void UpdateUpscaleSplitFromMouse(double mouseX)
    {
        var rect = GetImageDisplayRect(UpscaleStageBg, UpscaleResultImage, 10);
        if (rect.Width <= 1) return;
        double unscaledX = (mouseX - upscalePanX) / upscaleZoom;
        upscaleSplit = Math.Clamp((unscaledX - rect.Left) / rect.Width, 0.01, 0.99);
        ApplyUpscaleCompareClip();
        RedrawUpscaleOverlay();
    }

    void ApplyUpscaleCompareClip()
    {
        if (UpscaleOrigImage == null) return;
        if (upscaleView != UpscaleViewMode.Compare || upscaleResultBitmap == null)
        {
            UpscaleOrigImage.Clip = null;
            return;
        }
        double iw = UpscaleOrigImage.ActualWidth;
        double ih = UpscaleOrigImage.ActualHeight;
        if (iw <= 1 || ih <= 1) return;
        UpscaleOrigImage.Clip = new RectangleGeometry(new WpfRect(0, 0, iw * upscaleSplit, ih));
    }

    void RedrawUpscaleOverlay()
    {
        if (UpscaleOverlayCanvas == null) return;
        UpscaleOverlayCanvas.Children.Clear();
        if (upscaleView != UpscaleViewMode.Compare || upscaleResultBitmap == null) return;

        var rect = GetImageDisplayRect(UpscaleStageBg, UpscaleResultImage, 10);
        if (rect.Width < 10 || rect.Height < 10) return;

        double stageW = UpscaleStageBg.ActualWidth;
        double stageH = UpscaleStageBg.ActualHeight;
        double splitX = (rect.Left + rect.Width * upscaleSplit) * upscaleZoom + upscalePanX;
        if (splitX < 0 || splitX > stageW) return;

        double top = Math.Clamp(rect.Top * upscaleZoom + upscalePanY, 0, stageH);
        double bottom = Math.Clamp(rect.Bottom * upscaleZoom + upscalePanY, 0, stageH);
        if (bottom - top < 10) return;

        UpscaleOverlayCanvas.Children.Add(new Line
        {
            X1 = splitX,
            Y1 = top,
            X2 = splitX,
            Y2 = bottom,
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
        Canvas.SetTop(handle, (top + bottom) / 2 - 14);
        UpscaleOverlayCanvas.Children.Add(handle);
    }

    void UpscaleCopyResult(object sender, RoutedEventArgs e)
    {
        if (upscaleResultBitmap == null) return;
        try
        {
            using var pngStream = new MemoryStream();
            upscaleResultBitmap.Save(pngStream, ImageFormat.Png);
            var data = new Forms.DataObject();
            data.SetData("PNG", false, new MemoryStream(pngStream.ToArray()));
            data.SetData(Forms.DataFormats.Bitmap, true, upscaleResultBitmap);
            Forms.Clipboard.SetDataObject(data, true, 5, 60);
            Status.Text = "已复制高清超分 PNG 到剪贴板。";
        }
        catch { Status.Text = "剪贴板繁忙，请重试或直接另存为 PNG。"; }
    }

    const string RunningHubUpscaleUrl = "https://www.runninghub.ai/zh-cn/post/2129617868568870914?inviteCode=rh-v1495";

    void OpenRunningHubUpscale(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(RunningHubUpscaleUrl) { UseShellExecute = true });
            Status.Text = "已在浏览器打开 RunningHub 云端超分工作流（VOSR2 / Kandinsky2 / SeedVR2）。";
        }
        catch (Exception ex)
        {
            Status.Text = "无法打开链接：" + ex.Message;
        }
    }

    void UpscaleSaveResult(object sender, RoutedEventArgs e)
    {
        if (upscaleResultBitmap == null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存高清超分 PNG",
            Filter = "PNG 图片 (*.png)|*.png",
            FileName = $"{upscaleFileName ?? "FlyBox"}-upscaled.png"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            upscaleResultBitmap.Save(dlg.FileName, ImageFormat.Png);
            Status.Text = "已保存：" + System.IO.Path.GetFileName(dlg.FileName);
        }
        catch { Status.Text = "保存失败，请检查目录权限。"; }
    }
}
