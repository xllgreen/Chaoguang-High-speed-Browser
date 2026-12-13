using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using System.Globalization;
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
            await SavePngWithPickerAsync(png, "fullpage-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            var ask = new ContentDialog
            {
                XamlRoot = PageArea.XamlRoot,
                Title = "整页截图已保存",
                Content = "是否立即对截图进行本地文字识别（OCR）？识别在本机完成，不会上传图片。",
                PrimaryButtonText = "识别文字",
                CloseButtonText = "完成",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await ask.ShowAsync() == ContentDialogResult.Primary)
                await ShowOcrResultAsync(png);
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
        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 620,
            MinHeight = 320,
            MaxHeight = 460
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "本地 OCR 识别结果",
            Content = new ScrollViewer { Content = box, MaxHeight = 480 },
            PrimaryButtonText = "复制文本",
            SecondaryButtonText = "存入稍后读",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary
        };
        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            Status.Text = "OCR 文本已复制。";
        }
        else if (result == ContentDialogResult.Secondary)
        {
            var item = new ReadLaterItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = "OCR 识别文本 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                Url = Browser?.CoreWebView2?.Source ?? "ocr://local",
                Content = text,
                Excerpt = text.Replace("\n", " ").Trim().Substring(0, Math.Min(160, text.Length)),
                SavedAt = DateTime.Now
            };
            ReadLaterStore.Upsert(item);
            Status.Text = "OCR 文本已存入稍后读知识库。";
        }
    }

    private async Task AnnotateScreenshotAsync()
    {
        var core = Browser?.CoreWebView2;
        if (core == null) { await ShowMessageAsync("截图标注", "浏览器还未初始化。"); return; }
        byte[] png;
        try
        {
            Status.Text = "正在截取当前视口…";
            png = await PageCapture.CaptureViewportAsync(core);
        }
        catch (Exception ex) { await ShowMessageAsync("截图失败", ex.Message); return; }

        var bmp = new BitmapImage();
        using (var ms = new MemoryStream(png))
            await bmp.SetSourceAsync(ms.AsRandomAccessStream());

        const double W = 900, H = 600;
        var img = new Image { Source = bmp, Stretch = Stretch.Fill, Width = W, Height = H };
        var canvas = new Canvas { Width = W, Height = H, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)) };

        Windows.UI.Color penColor = Windows.UI.Color.FromArgb(255, 220, 40, 40);
        double thick = 3;
        bool drawing = false;
        Point? last = null;

        canvas.PointerPressed += (s, e) =>
        {
            drawing = true; last = e.GetCurrentPoint(canvas).Position;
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
            drawing = false; last = null;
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
            Title = "截图标注（画笔/颜色/粗细）",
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
            await SaveAnnotatedAsync(grid);
            dlg.Hide();
        };

        await dlg.ShowAsync();
        if (ocrRequested) await ShowOcrResultAsync(png);
    }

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
