using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace Edge18.Desktop;

internal static class PageCapture
{
    /// <summary>整页截图：优先 CDP captureBeyondViewport，失败回退到当前视口 CapturePreview。</summary>
    public static async Task<byte[]> CaptureFullPageAsync(CoreWebView2 core)
    {
        try
        {
            double w = 0, h = 0;
            string metrics = await core.CallDevToolsProtocolMethodAsync("Page.getLayoutMetrics", "{}");
            using (var m = JsonDocument.Parse(metrics))
            {
                var r = m.RootElement;
                JsonElement size = default;
                if (r.TryGetProperty("contentSize", out var cs)) size = cs;
                else if (r.TryGetProperty("cssContentSize", out var css)) size = css;
                if (size.ValueKind == JsonValueKind.Object)
                {
                    if (size.TryGetProperty("width", out var ww)) w = ww.GetDouble();
                    if (size.TryGetProperty("height", out var hh)) h = hh.GetDouble();
                }
            }
            if (w <= 0 || h <= 0) return await CaptureViewportAsync(core);
            w = Math.Min(w, 16000); h = Math.Min(h, 16000);
            string p = "{\"format\":\"png\",\"captureBeyondViewport\":true,\"clip\":{\"x\":0,\"y\":0,\"width\":" +
                       w.ToString(CultureInfo.InvariantCulture) + ",\"height\":" + h.ToString(CultureInfo.InvariantCulture) +
                       ",\"scale\":1}}";
            string shot = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", p);
            using var sd = JsonDocument.Parse(shot);
            string b64 = sd.RootElement.GetProperty("data").GetString();
            if (string.IsNullOrWhiteSpace(b64)) return await CaptureViewportAsync(core);
            return Convert.FromBase64String(b64);
        }
        catch (Exception ex)
        {
            AppLog.Write("SCREENSHOT", "整页捕获失败，回退视口：" + ex.Message);
            return await CaptureViewportAsync(core);
        }
    }

    public static async Task<byte[]> CaptureViewportAsync(CoreWebView2 core)
    {
        using var ras = new InMemoryRandomAccessStream();
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ras);
        using var ms = new MemoryStream();
        await ras.AsStreamForRead().CopyToAsync(ms);
        return ms.ToArray();
    }

    /// <summary>按物理像素矩形裁剪 PNG；坐标越界自动夹取，失败时返回原图。</summary>
    public static async Task<byte[]> CropPngAsync(byte[] src, int cx, int cy, int cw, int ch)
    {
        try
        {
            using var srcMs = new MemoryStream(src);
            var dec = await BitmapDecoder.CreateAsync(srcMs.AsRandomAccessStream());
            uint pw = dec.PixelWidth, ph = dec.PixelHeight;
            if (pw == 0 || ph == 0) return src;
            cx = Math.Clamp(cx, 0, (int)pw - 1);
            cy = Math.Clamp(cy, 0, (int)ph - 1);
            cw = Math.Min(cw, (int)pw - cx);
            ch = Math.Min(ch, (int)ph - cy);
            if (cw <= 0 || ch <= 0) return src;
            if (cx == 0 && cy == 0 && cw == (int)pw && ch == (int)ph) return src;

            var transform = new BitmapTransform
            {
                Bounds = new BitmapBounds { X = (uint)cx, Y = (uint)cy, Width = (uint)cw, Height = (uint)ch }
            };
            using var sb = await dec.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);

            using var outRas = new InMemoryRandomAccessStream();
            var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outRas);
            enc.SetSoftwareBitmap(sb);
            await enc.FlushAsync();
            using var outMs = new MemoryStream();
            await outRas.AsStreamForRead().CopyToAsync(outMs);
            return outMs.ToArray();
        }
        catch (Exception ex)
        {
            AppLog.Write("SCREENSHOT", "裁剪失败，返回原图：" + ex.Message);
            return src;
        }
    }

    /// <summary>本地 OCR（Windows.Media.Ocr），优先简体中文，其次用户配置语言；不上传任何图像。</summary>
    public static async Task<string> OcrAsync(byte[] png)
    {
        try
        {
            using var ms = new MemoryStream(png);
            var ras = ms.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(ras);
            using var bmp = await decoder.GetSoftwareBitmapAsync();
            var engine = Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("zh-Hans-CN"))
                         ?? Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null) return "（系统没有可用的本地 OCR 语言包。可在 Windows 设置 → 时间和语言 → 语言中添加“中文(简体)”离线识别。）";
            var result = await engine.RecognizeAsync(bmp);
            return result?.Text ?? "";
        }
        catch (Exception ex)
        {
            AppLog.Write("OCR", ex.ToString());
            return "（OCR 失败：" + ex.Message + "）";
        }
    }
}

// 全屏 GDI 捕获 + 无边框置顶框选窗：用于“捕获屏幕区域”（可含浏览器外内容）。
internal static class ScreenGrab
{
    private const uint SrcCopy = 0x00CC0020;
    private const uint MonitorDefaultToNearest = 2;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const uint WsPopup = 0x80000000;
    private const uint WsClipChildren = 0x02000000;
    private const uint WsClipSiblings = 0x04000000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExToolWindow = 0x00000080;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dc, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr h, ref MonitorInfo mi);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowLongPtrW(IntPtr h, int idx, IntPtr val);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int cbSize; public RectNative rcMonitor; public RectNative rcWork; public uint dwFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
        public uint biCompression; public uint biSizeImage; public int biXPels, biYPels; public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo { public BitmapInfoHeader bmiHeader; public uint bmiColors; }

    /// <summary>捕获窗口所在显示器的整屏，返回 PNG 字节与该显示器物理原点/尺寸。</summary>
    public static async Task<(byte[] png, int x, int y, int w, int h)?> CaptureMonitorAsync(IntPtr hwnd)
    {
        IntPtr hmon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(hmon, ref mi)) return null;
        int x = mi.rcMonitor.left, y = mi.rcMonitor.top;
        int w = mi.rcMonitor.right - mi.rcMonitor.left, h = mi.rcMonitor.bottom - mi.rcMonitor.top;
        if (w <= 0 || h <= 0) return null;

        byte[] bgra;
        IntPtr screen = IntPtr.Zero, mem = IntPtr.Zero, dib = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            screen = GetDC(IntPtr.Zero);
            mem = CreateCompatibleDC(screen);
            var bmi = new BitmapInfo();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>();
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h; // 自上而下
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0; // BI_RGB
            dib = CreateDIBSection(screen, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return null;
            old = SelectObject(mem, dib);
            if (!BitBlt(mem, 0, 0, w, h, screen, x, y, SrcCopy)) return null;
            bgra = new byte[w * h * 4];
            Marshal.Copy(bits, bgra, 0, bgra.Length);
        }
        catch (Exception ex)
        {
            AppLog.Write("SCREENSHOT", "GDI 捕获失败：" + ex.Message);
            return null;
        }
        finally
        {
            try { if (old != IntPtr.Zero) SelectObject(mem, old); } catch { }
            try { if (dib != IntPtr.Zero) DeleteObject(dib); } catch { }
            try { if (mem != IntPtr.Zero) DeleteDC(mem); } catch { }
            try { if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen); } catch { }
        }

        try
        {
            using var ras = new InMemoryRandomAccessStream();
            var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras);
            enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)w, (uint)h, 96, 96, bgra);
            await enc.FlushAsync();
            using var ms = new MemoryStream();
            await ras.AsStreamForRead().CopyToAsync(ms);
            return (ms.ToArray(), x, y, w, h);
        }
        catch (Exception ex)
        {
            AppLog.Write("SCREENSHOT", "屏幕编码失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>把一个已 Activate 的 WinUI 窗口去标题栏/边框、置顶并铺满指定物理显示器。</summary>
    public static void MakeBorderlessTopmost(IntPtr hwnd, int x, int y, int w, int h)
    {
        try
        {
            SetWindowLongPtrW(hwnd, GwlStyle, (IntPtr)unchecked((int)(WsPopup | WsClipChildren | WsClipSiblings)));
            SetWindowLongPtrW(hwnd, GwlExStyle, (IntPtr)unchecked((int)(WsExTopmost | WsExToolWindow)));
            SetWindowPos(hwnd, new IntPtr(-1), x, y, w, h, SwpFrameChanged | SwpShowWindow);
        }
        catch (Exception ex)
        {
            AppLog.Write("SCREENSHOT", "覆盖窗去边框/置顶失败：" + ex.Message);
        }
    }
}

// 全屏冻结截图上的框选覆盖层：拖动新建、框内移动、右下角蓝块调整大小，确认/取消/Esc。
internal static class ScreenSnip
{
    public static async Task<byte[]> RunAsync(byte[] monitorPng, int monX, int monY, int monW, int monH)
    {
        var win = new Microsoft.UI.Xaml.Window();
        var tcs = new TaskCompletionSource<byte[]>();

        BitmapImage bmp;
        using (var ms = new MemoryStream(monitorPng))
        {
            bmp = new BitmapImage();
            await bmp.SetSourceAsync(ms.AsRandomAccessStream());
        }

        var root = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Black) };
        var img = new Image { Source = bmp, Stretch = Stretch.Fill };
        var canvas = new Canvas { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(1, 0, 0, 0)) };

        var outer = new RectangleGeometry { Rect = new Rect(-20000, -20000, 40000, 40000) };
        var hole = new RectangleGeometry { Rect = new Rect(0, 0, 0, 0) };
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(outer);
        group.Children.Add(hole);
        var dim = new Microsoft.UI.Xaml.Shapes.Path { Data = group, Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(140, 0, 0, 0)) };
        var border = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 47, 123, 255)),
            StrokeThickness = 1.5,
            Visibility = Visibility.Collapsed
        };
        var grip = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Width = 14, Height = 14,
            Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 47, 123, 255)),
            Visibility = Visibility.Collapsed
        };
        var sizeLbl = new TextBlock
        {
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            FontSize = 12,
            Visibility = Visibility.Collapsed
        };
        canvas.Children.Add(dim);
        canvas.Children.Add(border);
        canvas.Children.Add(grip);
        canvas.Children.Add(sizeLbl);

        var hint = new TextBlock
        {
            Text = "拖动选择屏幕区域 · 框内拖动移动 · 右下角蓝块调整大小 · 双击/Enter 确认 · Esc 取消",
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap
        };
        var ok = new Button { Content = "确认" };
        var cancel = new Button { Content = "取消" };
        var bar = new Border
        {
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(210, 32, 32, 32)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 14, 0, 0),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { hint, ok, cancel } }
        };
        root.Children.Add(img);
        root.Children.Add(canvas);
        root.Children.Add(bar);
        win.Content = root;

        Rect sel = Rect.Empty;
        int mode = 0; // 0 无, 1 新建, 2 移动, 3 调整大小
        Point press = default;
        Rect selPress = Rect.Empty;
        double grabX = 0, grabY = 0;

        void UpdateVisuals()
        {
            bool has = !sel.IsEmpty && sel.Width > 2 && sel.Height > 2;
            hole.Rect = has ? sel : new Rect(0, 0, 0, 0);
            border.Visibility = grip.Visibility = sizeLbl.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
            if (!has) return;
            Canvas.SetLeft(border, sel.X);
            Canvas.SetTop(border, sel.Y);
            border.Width = sel.Width;
            border.Height = sel.Height;
            Canvas.SetLeft(grip, sel.Right - 7);
            Canvas.SetTop(grip, sel.Bottom - 7);
            double sx = monW / Math.Max(1, canvas.ActualWidth);
            double sy = monH / Math.Max(1, canvas.ActualHeight);
            sizeLbl.Text = (int)(sel.Width * sx) + " × " + (int)(sel.Height * sy);
            Canvas.SetLeft(sizeLbl, sel.X);
            Canvas.SetTop(sizeLbl, Math.Max(0, sel.Y - 20));
        }

        canvas.PointerPressed += (s, e) =>
        {
            var p = e.GetCurrentPoint(canvas).Position;
            press = p;
            selPress = sel;
            bool nearGrip = !sel.IsEmpty && sel.Width > 10 &&
                Math.Abs(p.X - sel.Right) <= 16 && Math.Abs(p.Y - sel.Bottom) <= 16;
            if (nearGrip) mode = 3;
            else if (!sel.IsEmpty && sel.Width > 4 && sel.Contains(p))
            {
                mode = 2;
                grabX = p.X - sel.X;
                grabY = p.Y - sel.Y;
            }
            else
            {
                mode = 1;
                sel = new Rect(p.X, p.Y, 0, 0);
            }
            try { canvas.CapturePointer(e.Pointer); } catch { }
            UpdateVisuals();
        };
        canvas.PointerMoved += (s, e) =>
        {
            if (mode == 0) return;
            var p = e.GetCurrentPoint(canvas).Position;
            if (mode == 1)
            {
                double x = Math.Min(press.X, p.X), y = Math.Min(press.Y, p.Y);
                sel = new Rect(x, y, Math.Abs(p.X - press.X), Math.Abs(p.Y - press.Y));
            }
            else if (mode == 2 && !selPress.IsEmpty)
            {
                sel = new Rect(selPress.X + (p.X - press.X), selPress.Y + (p.Y - press.Y), selPress.Width, selPress.Height);
            }
            else if (mode == 3)
            {
                sel = new Rect(sel.X, sel.Y, Math.Max(24, p.X - sel.X), Math.Max(24, p.Y - sel.Y));
            }
            UpdateVisuals();
        };
        canvas.PointerReleased += (s, e) =>
        {
            mode = 0;
            try { canvas.ReleasePointerCapture(e.Pointer); } catch { }
        };
        canvas.DoubleTapped += async (_, _) => { if (!sel.IsEmpty && sel.Width > 5) await ConfirmAsync(); };

        async Task ConfirmAsync()
        {
            if (sel.IsEmpty || sel.Width < 5 || sel.Height < 5)
            {
                hint.Text = "请先在屏幕上拖动选择一个区域，再点确认。";
                return;
            }
            if (tcs.Task.IsCompleted) return;
            double sx = monW / Math.Max(1, canvas.ActualWidth);
            double sy = monH / Math.Max(1, canvas.ActualHeight);
            int px = Math.Clamp((int)(sel.X * sx), 0, monW - 1);
            int py = Math.Clamp((int)(sel.Y * sy), 0, monH - 1);
            int pw = Math.Min((int)(sel.Width * sx), monW - px);
            int ph = Math.Min((int)(sel.Height * sy), monH - py);
            byte[] cropped = await PageCapture.CropPngAsync(monitorPng, px, py, pw, ph);
            tcs.TrySetResult(cropped);
            try { win.Close(); } catch { }
        }

        ok.Click += async (_, _) => await ConfirmAsync();
        cancel.Click += (_, _) =>
        {
            tcs.TrySetResult(null);
            try { win.Close(); } catch { }
        };
        win.Closed += (_, _) => tcs.TrySetResult(null);
        root.KeyDown += (s, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                tcs.TrySetResult(null);
                try { win.Close(); } catch { }
            }
        };

        win.Activate();
        try { ok.Focus(FocusState.Programmatic); } catch { }
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
            ScreenGrab.MakeBorderlessTopmost(hwnd, monX, monY, monW, monH);
        }
        catch { }

        return await tcs.Task;
    }
}

public sealed partial class MainWindow
{
    private async Task SavePngWithPickerAsync(byte[] png, string suggested)
    {
        var picker = new FileSavePicker { SuggestedFileName = suggested, SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file == null) return;
        await File.WriteAllBytesAsync(file.Path, png);
        Status.Text = "截图已保存：" + file.Path;
        AppLog.Write("SCREENSHOT", "保存 " + file.Path + " (" + png.Length + " bytes)");
    }

    private async Task FullPageScreenshotAsync()
    {
        var core = Browser?.CoreWebView2;
        if (core == null) { await ShowMessageAsync("整页截图", "浏览器还未初始化。"); return; }
        try
        {
            Status.Text = "正在整页截图…";
            byte[] png = await PageCapture.CaptureFullPageAsync(core);
            Status.Text = "整页截图完成，可标注 / OCR / 保存。";
            await OpenEditorAsync(png, "整页截图");
        }
        catch (Exception ex)
        {
            AppLog.Write("SCREENSHOT", ex.ToString());
            await ShowMessageAsync("整页截图失败", ex.Message);
        }
    }

    private async Task ShowOcrResultAsync(byte[] png)
    {
        Status.Text = "正在本地识别文字…";
        string text = await PageCapture.OcrAsync(png);
        Status.Text = "OCR 完成。";
        text = text ?? "";
        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 620,
            MinHeight = 300,
            MaxHeight = 440
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);

        ContentDialog dlg = null;

        var copyBtn = new Button { Content = "复制文本" };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                data.SetText(text);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
                copyBtn.Content = "已复制 ✓";
                Status.Text = "OCR 文本已复制。";
            }
            catch (Exception ex) { Status.Text = "复制失败：" + ex.Message; }
        };

        var translateBtn = new Button { Content = "翻译 / 朗读" };
        translateBtn.Click += (_, _) =>
        {
            try { dlg?.Hide(); } catch { }
            var ttsCore = Browser?.CoreWebView2;
            RunAfterDialogCloses(() => _ = TranslateTextAsync(text, ttsCore, "OCR 翻译"));
        };

        var saveBtn = new Button { Content = "存为笔记" };
        saveBtn.Click += (_, _) =>
        {
            try
            {
                // 先在“折叠空白后”的字符串上截断，避免识别结果全是空白时 Trim 后长度为 0 而 Substring 越界。
                string flat = text.Replace("\r", " ").Replace("\n", " ").Trim();
                var item = new ReadLaterItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Title = "OCR 识别文本 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                    Url = Browser?.CoreWebView2?.Source ?? "ocr://local",
                    Content = text,
                    Excerpt = flat.Length > 160 ? flat.Substring(0, 160) : flat,
                    SavedAt = DateTime.Now
                };
                ReadLaterStore.Upsert(item);
                saveBtn.Content = "已存 ✓";
                saveBtn.IsEnabled = false;
                Status.Text = "OCR 文本已存入稍后读知识库。";
            }
            catch (Exception ex) { Status.Text = "保存笔记失败：" + ex.Message; }
        };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(copyBtn);
        actions.Children.Add(translateBtn);
        actions.Children.Add(saveBtn);

        var ocrPanel = new StackPanel { Spacing = 8 };
        ocrPanel.Children.Add(new ScrollViewer { Content = box, MaxHeight = 420 });
        ocrPanel.Children.Add(actions);

        dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "本地 OCR 识别结果",
            Content = ocrPanel,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        await dlg.ShowAsync();
    }

    // 更多工具“截图标注 / OCR”快捷入口：截取当前视口后进入统一编辑器（标注 / OCR / 保存）。
    private async Task AnnotateScreenshotAsync()
    {
        var core = Browser?.CoreWebView2;
        if (core == null) { await ShowMessageAsync("截图标注", "浏览器还未初始化。"); return; }
        try
        {
            Status.Text = "正在截取当前视口…";
            byte[] png = await PageCapture.CaptureViewportAsync(core);
            await OpenEditorAsync(png, "截图标注 / OCR");
        }
        catch (Exception ex)
        {
            AppLog.Write("SCREENSHOT", ex.ToString());
            await ShowMessageAsync("截图失败", ex.Message);
        }
    }

    // 统一的截图标注 / OCR / 保存编辑器：三种截图模式最终都进入这里，而不是直接另存为就结束。
    private async Task OpenEditorAsync(byte[] png, string title)
    {
        if (png == null || png.Length == 0) { await ShowMessageAsync(title, "没有获取到图像。"); return; }

        var bmp = new BitmapImage();
        using (var ms0 = new MemoryStream(png))
            await bmp.SetSourceAsync(ms0.AsRandomAccessStream());

        double pw = bmp.PixelWidth > 0 ? bmp.PixelWidth : 900;
        double ph = bmp.PixelHeight > 0 ? bmp.PixelHeight : 600;
        const double maxW = 1000, maxH = 620;
        double scale = Math.Min(maxW / pw, maxH / ph);
        double W = Math.Max(160, pw * scale);
        double H = Math.Max(120, ph * scale);

        var img = new Image { Source = bmp, Stretch = Stretch.Fill, Width = W, Height = H };
        var canvas = new Canvas { Width = W, Height = H, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)) };

        Windows.UI.Color penColor = Windows.UI.Color.FromArgb(255, 220, 40, 40);
        double thick = 3;
        bool drawing = false;
        Point? last = null;

        canvas.PointerPressed += (s, e) =>
        {
            drawing = true;
            last = e.GetCurrentPoint(canvas).Position;
            try { canvas.CapturePointer(e.Pointer); } catch { }
        };
        canvas.PointerMoved += (s, e) =>
        {
            if (!drawing) return;
            var pos = e.GetCurrentPoint(canvas).Position;
            if (last is Point p)
            {
                canvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
                {
                    X1 = p.X, Y1 = p.Y, X2 = pos.X, Y2 = pos.Y,
                    Stroke = new SolidColorBrush(penColor),
                    StrokeThickness = thick,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                });
            }
            last = pos;
        };
        canvas.PointerReleased += (s, e) =>
        {
            drawing = false;
            last = null;
            try { canvas.ReleasePointerCapture(e.Pointer); } catch { }
        };

        var colorBox = new ComboBox { Width = 90 };
        colorBox.Items.Add("红色"); colorBox.Items.Add("蓝色"); colorBox.Items.Add("黑色"); colorBox.Items.Add("绿色");
        colorBox.SelectedIndex = 0;
        colorBox.SelectionChanged += (_, _) =>
        {
            penColor = colorBox.SelectedIndex switch
            {
                1 => Windows.UI.Color.FromArgb(255, 30, 90, 220),
                2 => Windows.UI.Color.FromArgb(255, 20, 20, 20),
                3 => Windows.UI.Color.FromArgb(255, 30, 150, 60),
                _ => Windows.UI.Color.FromArgb(255, 220, 40, 40)
            };
        };
        var sizeSlider = new Slider { Minimum = 1, Maximum = 14, Value = 3, Width = 140 };
        sizeSlider.ValueChanged += (_, e) => thick = e.NewValue;
        var clearBtn = new Button { Content = "清除标注" };
        clearBtn.Click += (_, _) => canvas.Children.Clear();
        var ocrBtn = new Button { Content = "OCR 识别" };

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { colorBox, sizeSlider, clearBtn, ocrBtn } };
        var grid = new Grid { Width = W, Height = H };
        grid.Children.Add(img);
        grid.Children.Add(canvas);
        var view = new StackPanel { Spacing = 8, Children = { toolbar, grid } };

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = title + " · 标注 / OCR",
            Content = view,
            PrimaryButtonText = "保存 PNG",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary
        };

        bool ocrRequested = false;
        ocrBtn.Click += (_, _) => { ocrRequested = true; dlg.Hide(); };
        dlg.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            try
            {
                if (canvas.Children.Count > 0)
                    await SaveAnnotatedAsync(grid);
                else
                    await SavePngWithPickerAsync(png, "chaoguang-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                dlg.Hide();
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("保存失败", ex.Message);
            }
        };

        await dlg.ShowAsync();
        if (ocrRequested) await ShowOcrResultAsync(png);
    }

    // ===== 网页内“捕获区域”：注入框选覆盖层，回传 CSS 像素矩形，再裁剪视口截图 =====
    private sealed class RegionSelection
    {
        public double X, Y, W, H, ViewW, ViewH;
    }

    private TaskCompletionSource<RegionSelection> regionTcs;
    private CoreWebView2 regionCore;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreWebView2, object> regionWired = new();

    private void AttachRegionCapture(CoreWebView2 core)
    {
        if (core == null) return;
        if (regionWired.TryGetValue(core, out _)) return;
        regionWired.Add(core, new object());
        core.WebMessageReceived += Region_OnWebMessage;
    }

    private void Region_OnWebMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            if (regionTcs == null || regionCore == null || !ReferenceEquals(sender, regionCore)) return;
            string json;
            try { json = args.TryGetWebMessageAsString(); } catch { return; } // 非字符串消息（其它桥）直接忽略
            if (string.IsNullOrWhiteSpace(json)) return;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var te)) return;
            string type = te.GetString();
            if (type == "cg-shot-cancel") { regionTcs.TrySetResult(null); return; }
            if (type != "cg-shot-region") return; // 其它桥消息（如密码保存）忽略
            double GetNum(string k) => root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
            var sel = new RegionSelection
            {
                X = GetNum("x"), Y = GetNum("y"), W = GetNum("width"), H = GetNum("height"),
                ViewW = GetNum("vw"), ViewH = GetNum("vh")
            };
            if (sel.W <= 2 || sel.H <= 2) { regionTcs.TrySetResult(null); return; }
            regionTcs.TrySetResult(sel);
        }
        catch { }
    }

    private Task<RegionSelection> CaptureRegionAsync(CoreWebView2 core)
    {
        if (regionTcs != null && !regionTcs.Task.IsCompleted) regionTcs.TrySetResult(null);
        regionCore = core;
        regionTcs = new TaskCompletionSource<RegionSelection>();
        _ = core.ExecuteScriptAsync(RegionOverlayJs);
        return regionTcs.Task;
    }

    private async Task RegionScreenshotFlowAsync(CoreWebView2 core)
    {
        Status.Text = "在网页上拖动框选区域，确认后进入标注…";
        var sel = await CaptureRegionAsync(core);
        if (sel == null) { Status.Text = "已取消区域截图。"; return; }

        byte[] vp = await PageCapture.CaptureViewportAsync(core);
        uint pw, ph;
        using (var ms = new MemoryStream(vp))
        {
            var d = await BitmapDecoder.CreateAsync(ms.AsRandomAccessStream());
            pw = d.PixelWidth;
            ph = d.PixelHeight;
        }
        double sx = sel.ViewW > 0 ? pw / sel.ViewW : 1;
        double sy = sel.ViewH > 0 ? ph / sel.ViewH : 1;
        int px = (int)(sel.X * sx), py = (int)(sel.Y * sy);
        int cw = (int)(sel.W * sx), ch = (int)(sel.H * sy);
        byte[] cropped = await PageCapture.CropPngAsync(vp, px, py, cw, ch);
        await OpenEditorAsync(cropped, "区域截图");
    }

    private async Task ScreenScreenshotFlowAsync()
    {
        Status.Text = "正在捕获屏幕…";
        var cap = await ScreenGrab.CaptureMonitorAsync(App.CurrentWindowHandle);
        if (cap == null)
        {
            await ShowMessageAsync("屏幕截图", "无法捕获屏幕（GDI 初始化失败），可改用网页区域或整页截图。");
            return;
        }
        var (png, x, y, w, h) = cap.Value;
        byte[] cropped = await ScreenSnip.RunAsync(png, x, y, w, h);
        await Task.Delay(150); // 等覆盖窗完全关闭，避免编辑器被遮挡
        if (cropped == null) { Status.Text = "已取消屏幕区域截图。"; return; }
        await OpenEditorAsync(cropped, "屏幕区域截图");
    }

    // 右键“截图” / 更多工具“网页截图”统一入口：三选一，随后进入标注·OCR·保存编辑器。
    private async Task StartScreenshotFlowAsync()
    {
        var core = Browser?.CoreWebView2;
        if (core == null) { await ShowMessageAsync("截图", "浏览器还未初始化。"); return; }

        int choice = -1;
        var panel = new StackPanel { Spacing = 10 };
        var b1 = new Button { Content = "捕获区域（在当前网页中拖动框选，可移动 / 调整大小）", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        var b2 = new Button { Content = "捕获屏幕区域（框选整个屏幕的任意范围，可包含浏览器外内容）", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        var b3 = new Button { Content = "捕获整页（整个可滚动网页，高清捕获）", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        panel.Children.Add(b1);
        panel.Children.Add(b2);
        panel.Children.Add(b3);

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "选择截图方式",
            Content = panel,
            CloseButtonText = "取消"
        };
        b1.Click += (_, _) => { choice = 0; dlg.Hide(); };
        b2.Click += (_, _) => { choice = 1; dlg.Hide(); };
        b3.Click += (_, _) => { choice = 2; dlg.Hide(); };
        await dlg.ShowAsync();

        if (choice == 0) await RegionScreenshotFlowAsync(core);
        else if (choice == 1) await ScreenScreenshotFlowAsync();
        else if (choice == 2) await FullPageScreenshotAsync();
    }

    // 网页内框选覆盖层：纯单引号 JS（C# 逐字字符串），确认/取消通过 postMessage 回传字符串 JSON。
    private const string RegionOverlayJs = @"
(function(){
  try{
    var old=document.getElementById('__cg_shot'); if(old&&old.remove) old.remove();
    var Z=2147483647;
    var ov=document.createElement('div'); ov.id='__cg_shot';
    ov.style.cssText='position:fixed;inset:0;overflow:hidden;z-index:'+Z+';cursor:crosshair;user-select:none;-webkit-user-select:none;';
    var dim=document.createElement('div');
    dim.style.cssText='position:absolute;inset:0;background:rgba(0,0,0,0.45);';
    var sel=document.createElement('div');
    sel.style.cssText='position:absolute;display:none;left:0;top:0;width:0;height:0;border:1.5px solid #2f7bff;background:rgba(47,123,255,0.10);box-shadow:0 0 0 9999px rgba(0,0,0,0.45);box-sizing:border-box;';
    var grip=document.createElement('div');
    grip.style.cssText='position:absolute;right:-7px;bottom:-7px;width:14px;height:14px;background:#2f7bff;border:1px solid #fff;box-sizing:border-box;cursor:nwse-resize;';
    sel.appendChild(grip);
    var sizeLbl=document.createElement('div');
    sizeLbl.style.cssText='position:fixed;display:none;background:rgba(47,123,255,0.92);color:#fff;font:12px/1.4 sans-serif;padding:2px 6px;border-radius:4px;pointer-events:none;';
    var bar=document.createElement('div'); bar.id='__cg_bar';
    bar.style.cssText='position:fixed;left:50%;top:14px;transform:translateX(-50%);display:flex;align-items:center;gap:10px;background:rgba(28,28,30,0.92);color:#fff;font:13px/1.4 sans-serif;padding:8px 12px;border-radius:8px;box-shadow:0 4px 18px rgba(0,0,0,0.4);';
    var hint=document.createElement('span'); hint.textContent='拖动框选 · 框内移动 · 右下角蓝块调整大小';
    var ok=document.createElement('button'); ok.textContent='确认';
    ok.style.cssText='background:#2f7bff;color:#fff;border:0;border-radius:6px;padding:5px 14px;cursor:pointer;font:13px sans-serif;';
    var cancel=document.createElement('button'); cancel.textContent='取消';
    cancel.style.cssText='background:rgba(255,255,255,0.16);color:#fff;border:0;border-radius:6px;padding:5px 14px;cursor:pointer;font:13px sans-serif;';
    bar.appendChild(hint); bar.appendChild(ok); bar.appendChild(cancel);
    ov.appendChild(dim); ov.appendChild(sel); ov.appendChild(sizeLbl); ov.appendChild(bar);
    document.documentElement.appendChild(ov);

    var rect={x:0,y:0,w:0,h:0}, mode=0, start=null, grabX=0, grabY=0;
    function norm(a,b,c,d){ return {x:Math.min(a,c), y:Math.min(b,d), w:Math.abs(c-a), h:Math.abs(d-b)}; }
    function render(){
      if(rect.w>2 && rect.h>2){
        sel.style.display='block';
        sel.style.left=rect.x+'px'; sel.style.top=rect.y+'px';
        sel.style.width=rect.w+'px'; sel.style.height=rect.h+'px';
        sizeLbl.style.display='block';
        sizeLbl.textContent=Math.round(rect.w)+' × '+Math.round(rect.h);
        sizeLbl.style.left=rect.x+'px';
        sizeLbl.style.top=Math.max(0,rect.y-22)+'px';
      } else { sel.style.display='none'; sizeLbl.style.display='none'; }
    }
    ov.addEventListener('pointerdown', function(e){
      if(e.target && e.target.closest && e.target.closest('#__cg_bar')) return;
      var p={x:e.clientX,y:e.clientY};
      var gx=rect.x+rect.w, gy=rect.y+rect.h;
      var nearGrip = rect.w>10 && Math.abs(p.x-gx)<=16 && Math.abs(p.y-gy)<=16;
      if(nearGrip){ mode=3; }
      else if(rect.w>4 && rect.h>4 && p.x>=rect.x && p.x<=rect.x+rect.w && p.y>=rect.y && p.y<=rect.y+rect.h){ mode=2; grabX=p.x-rect.x; grabY=p.y-rect.y; }
      else { mode=1; start=p; rect={x:p.x,y:p.y,w:0,h:0}; dim.style.display='none'; sel.style.display='block'; }
      try{ ov.setPointerCapture(e.pointerId); }catch(_){}
      e.preventDefault();
    });
    ov.addEventListener('pointermove', function(e){
      if(!mode) return;
      var p={x:e.clientX,y:e.clientY};
      if(mode===1){ rect=norm(start.x,start.y,p.x,p.y); }
      else if(mode===2){ rect.x=p.x-grabX; rect.y=p.y-grabY; }
      else if(mode===3){ rect.w=Math.max(20,p.x-rect.x); rect.h=Math.max(20,p.y-rect.y); }
      render();
    });
    function end(){ mode=0; }
    ov.addEventListener('pointerup', end);
    ov.addEventListener('pointercancel', end);
    function cleanup(){ try{ ov.remove(); }catch(_){} }
    function post(o){ try{ window.chrome.webview.postMessage(JSON.stringify(o)); }catch(_){} }
    ok.addEventListener('click', function(e){
      e.stopPropagation();
      if(rect.w<5 || rect.h<5){ hint.textContent='请先在页面上拖动选择一个区域'; return; }
      var out={type:'cg-shot-region', x:rect.x, y:rect.y, width:rect.w, height:rect.h, vw:window.innerWidth, vh:window.innerHeight};
      cleanup();
      requestAnimationFrame(function(){ requestAnimationFrame(function(){ post(out); }); });
    });
    cancel.addEventListener('click', function(e){ e.stopPropagation(); cleanup(); post({type:'cg-shot-cancel'}); });
  }catch(err){ try{ window.chrome.webview.postMessage(JSON.stringify({type:'cg-shot-cancel'})); }catch(_){} }
})();
";

    private async Task SaveAnnotatedAsync(FrameworkElement element)
    {
        try
        {
            var rtb = new RenderTargetBitmap();
            await rtb.RenderAsync(element);
            var pixels = await rtb.GetPixelsAsync();
            byte[] data = pixels.ToArray();

            var picker = new FileSavePicker { SuggestedFileName = "annotated-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            using var ras = new InMemoryRandomAccessStream();
            var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras);
            enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                (uint)rtb.PixelWidth, (uint)rtb.PixelHeight, 96, 96, data);
            await enc.FlushAsync();

            using var fs = await file.OpenAsync(FileAccessMode.ReadWrite);
            fs.Seek(0);
            await RandomAccessStream.CopyAsync(ras.GetInputStreamAt(0), fs.GetOutputStreamAt(0));
            Status.Text = "标注截图已保存：" + file.Path;
        }
        catch (Exception ex)
        {
            AppLog.Write("SCREENSHOT", "保存标注失败：" + ex);
            await ShowMessageAsync("保存标注失败", ex.Message);
        }
    }
}
