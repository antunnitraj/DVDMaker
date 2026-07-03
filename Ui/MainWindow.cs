using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using DVDMaker.Core.Platform;

namespace DVDMaker.Ui;

public sealed class MainWindow : Window
{
    // Inputs
    private readonly TextBox _txtVideo = new() { Watermark = "Video file (drag & drop works too)" };
    private readonly TextBox _txtSub = new() { Watermark = "Subtitles — optional (.srt, .ass…)" };
    private readonly TextBox _txtOut = new() { Watermark = "Output .iso" };

    // Options
    private readonly RadioButton _rbPal = new() { Content = "PAL (Europe)", IsChecked = true, GroupName = "tv" };
    private readonly RadioButton _rbNtsc = new() { Content = "NTSC (US/Japan)", GroupName = "tv" };
    private readonly RadioButton _rbAspAuto = new() { Content = "Auto", IsChecked = true, GroupName = "asp" };
    private readonly RadioButton _rbAsp43 = new() { Content = "4:3", GroupName = "asp" };
    private readonly RadioButton _rbAsp169 = new() { Content = "16:9", GroupName = "asp" };

    // Actions / feedback
    private readonly Button _btnBuild = new() { Content = "Create DVD ISO", IsEnabled = false };
    private readonly Button _btnCancel = new() { Content = "Cancel", IsEnabled = false };
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 100, Height = 18 };
    private readonly TextBlock _lblStatus = new() { Text = "Ready." };
    private readonly TextBox _txtLog = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
        FontFamily = new FontFamily("Cascadia Mono,Consolas,DejaVu Sans Mono,monospace"), FontSize = 12,
    };

    // FFmpeg banner
    private readonly Border _ffBanner;
    private readonly TextBlock _ffText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _btnInstallFf = new() { Content = "Install FFmpeg" };

    private FfmpegPaths _ffmpeg = new();
    private CancellationTokenSource? _cts;
    private bool _busy;

    private static readonly string[] VideoExts =
        { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".m4v", ".mpg", ".mpeg", ".ts", ".webm", ".flv" };
    private static readonly string[] SubExts = { ".srt", ".ass", ".ssa", ".sub" };

    public MainWindow()
    {
        Title = "DVDMaker";
        Width = 760; Height = 640;
        MinWidth = 640; MinHeight = 520;

        try { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://DVDMaker/Assets/dvdmaker.ico"))); }
        catch { /* icon is a nicety */ }

        _ffBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF4, 0xCE)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0xC0, 0x60)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10),
            IsVisible = false,
            Child = BuildBannerContent(),
        };

        Content = BuildLayout();
        WireEvents();
        RefreshFfmpeg();
    }

    // ------------------------------------------------------------------ layout

    private Control BuildBannerContent()
    {
        var panel = new DockPanel { LastChildFill = true };
        if (OperatingSystem.IsWindows())
        {
            DockPanel.SetDock(_btnInstallFf, Dock.Right);
            _btnInstallFf.Margin = new Thickness(10, 0, 0, 0);
            panel.Children.Add(_btnInstallFf);
        }
        panel.Children.Add(_ffText);
        return panel;
    }

    private Control BuildLayout()
    {
        var root = new Grid
        {
            Margin = new Thickness(14),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,*"),
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
        };

        var row = 0;
        Grid.SetRow(_ffBanner, row); Grid.SetColumnSpan(_ffBanner, 3);
        _ffBanner.Margin = new Thickness(0, 0, 0, 10);
        root.Children.Add(_ffBanner);
        row++;

        AddFileRow(root, row++, "Video", _txtVideo, BrowseVideo);
        AddFileRow(root, row++, "Subtitles", _txtSub, BrowseSub);
        AddFileRow(root, row++, "Save ISO as", _txtOut, BrowseOut);

        // TV standard + aspect
        var opts = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 14,
            Margin = new Thickness(0, 8, 0, 2),
        };
        opts.Children.Add(new TextBlock { Text = "TV system:", VerticalAlignment = VerticalAlignment.Center });
        opts.Children.Add(_rbPal);
        opts.Children.Add(_rbNtsc);
        opts.Children.Add(new TextBlock { Text = "    Aspect:", VerticalAlignment = VerticalAlignment.Center });
        opts.Children.Add(_rbAspAuto);
        opts.Children.Add(_rbAsp43);
        opts.Children.Add(_rbAsp169);
        Grid.SetRow(opts, row); Grid.SetColumnSpan(opts, 3);
        root.Children.Add(opts);
        row++;

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10,
            Margin = new Thickness(0, 10, 0, 10),
        };
        _btnBuild.Padding = new Thickness(18, 8, 18, 8);
        _btnBuild.FontWeight = FontWeight.SemiBold;
        buttons.Children.Add(_btnBuild);
        buttons.Children.Add(_btnCancel);
        Grid.SetRow(buttons, row); Grid.SetColumnSpan(buttons, 3);
        root.Children.Add(buttons);
        row++;

        Grid.SetRow(_bar, row); Grid.SetColumnSpan(_bar, 3);
        root.Children.Add(_bar);
        row++;

        _lblStatus.Margin = new Thickness(0, 6, 0, 6);
        Grid.SetRow(_lblStatus, row); Grid.SetColumnSpan(_lblStatus, 3);
        root.Children.Add(_lblStatus);
        row++;

        var logExp = new Expander
        {
            Header = "Log",
            IsExpanded = false,
            Content = _txtLog,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _txtLog.MinHeight = 160;
        Grid.SetRow(logExp, row + 1); Grid.SetColumnSpan(logExp, 3);
        root.Children.Add(logExp);

        // drag & drop
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnDrop);

        return root;
    }

    private void AddFileRow(Grid root, int row, string label, TextBox box, Func<Task> browse)
    {
        var lbl = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            MinWidth = 90,
        };
        Grid.SetRow(lbl, row); Grid.SetColumn(lbl, 0);
        root.Children.Add(lbl);

        box.Margin = new Thickness(0, 3, 0, 3);
        Grid.SetRow(box, row); Grid.SetColumn(box, 1);
        root.Children.Add(box);

        var btn = new Button { Content = "Browse…", Margin = new Thickness(8, 3, 0, 3) };
        btn.Click += async (_, _) => await browse();
        Grid.SetRow(btn, row); Grid.SetColumn(btn, 2);
        root.Children.Add(btn);
    }

    // ------------------------------------------------------------------ events

    private void WireEvents()
    {
        _btnBuild.Click += async (_, _) => await OnBuild();
        _btnCancel.Click += (_, _) => _cts?.Cancel();
        _btnInstallFf.Click += async (_, _) => await OnInstallFfmpeg();
        _txtVideo.TextChanged += (_, _) => { SuggestOutput(); UpdateBuildEnabled(); };
        _txtOut.TextChanged += (_, _) => UpdateBuildEnabled();
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var files = e.Data.GetFiles();
        if (files == null) return;
        foreach (var f in files)
        {
            var path = f.TryGetLocalPath();
            if (path == null) continue;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (SubExts.Contains(ext) && string.IsNullOrWhiteSpace(_txtSub.Text)) _txtSub.Text = path;
            else if (VideoExts.Contains(ext) && string.IsNullOrWhiteSpace(_txtVideo.Text)) _txtVideo.Text = path;
        }
    }

    private async Task BrowseVideo()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a video",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Video files")
                {
                    Patterns = VideoExts.Select(x => "*" + x).ToArray(),
                    MimeTypes = new[] { "video/*" },
                },
                FilePickerFileTypes.All,
            },
        });
        var p = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (p != null) _txtVideo.Text = p;
    }

    private async Task BrowseSub()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a subtitle file",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Subtitles") { Patterns = SubExts.Select(x => "*" + x).ToArray() },
                FilePickerFileTypes.All,
            },
        });
        var p = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (p != null) _txtSub.Text = p;
    }

    private async Task BrowseOut()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save DVD ISO as",
            SuggestedFileName = SuggestedIsoName(),
            DefaultExtension = "iso",
            FileTypeChoices = new[] { new FilePickerFileType("DVD image") { Patterns = new[] { "*.iso" } } },
        });
        var p = file?.TryGetLocalPath();
        if (p != null) _txtOut.Text = p;
    }

    private string SuggestedIsoName()
    {
        var v = _txtVideo.Text?.Trim() ?? "";
        return v.Length > 0 ? Path.GetFileNameWithoutExtension(v) + ".iso" : "dvd.iso";
    }

    private void SuggestOutput()
    {
        var v = _txtVideo.Text?.Trim() ?? "";
        if (v.Length == 0 || !string.IsNullOrWhiteSpace(_txtOut.Text)) return;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(v)) ?? "";
            _txtOut.Text = Path.Combine(dir, Path.GetFileNameWithoutExtension(v) + ".iso");
        }
        catch { /* invalid path chars */ }
    }

    // ------------------------------------------------------------------ build

    private async Task OnBuild()
    {
        if (_busy) return;
        var video = _txtVideo.Text?.Trim() ?? "";
        var output = _txtOut.Text?.Trim() ?? "";
        var sub = _txtSub.Text?.Trim() ?? "";

        if (video.Length == 0 || !File.Exists(video))
        {
            await Dialogs.Info(this, "Please choose a valid video file.");
            return;
        }
        if (output.Length == 0)
        {
            await Dialogs.Info(this, "Please choose where to save the ISO.");
            return;
        }
        if (!output.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) output += ".iso";
        if (!_ffmpeg.Found)
        {
            await Dialogs.Info(this, FfmpegLocator.InstallInstructions());
            return;
        }

        var opts = new DvdOptions
        {
            VideoPath = video,
            SubtitlePath = sub.Length > 0 ? sub : null,
            OutputIso = output,
            Standard = _rbNtsc.IsChecked == true ? TvStandard.Ntsc : TvStandard.Pal,
            Aspect = _rbAsp43.IsChecked == true ? AspectMode.Standard43
                   : _rbAsp169.IsChecked == true ? AspectMode.Wide169
                   : AspectMode.Auto,
        };

        _cts = new CancellationTokenSource();
        SetBusy(true);
        _txtLog.Text = "";

        var builder = new DvdBuilder(_ffmpeg);
        builder.Log += line => Ui(() => AppendLog(line));
        builder.Stage += (stage, frac) => Ui(() =>
        {
            _lblStatus.Text = frac >= 0 ? $"{stage}… {frac * 100:0}%" : $"{stage}…";
            _bar.IsIndeterminate = frac < 0;
            if (frac >= 0) _bar.Value = Math.Clamp(frac * 100, 0, 100);
        });

        try
        {
            await builder.BuildAsync(opts, _cts.Token);
            _lblStatus.Text = "Done.";
            FinishSound.Play();
        }
        catch (OperationCanceledException)
        {
            _lblStatus.Text = "Cancelled.";
            AppendLog("Cancelled by user.");
        }
        catch (Exception ex)
        {
            _lblStatus.Text = "Failed.";
            AppendLog("ERROR: " + ex.Message);
            await Dialogs.Error(this, ex.Message);
        }
        finally
        {
            SetBusy(false);
            _cts.Dispose();
            _cts = null;
        }
    }

    private async Task OnInstallFfmpeg()
    {
        SetBusy(true);
        try
        {
            AppendLog("Checking for winget…");
            if (!await Winget.IsAvailableAsync(CancellationToken.None))
            {
                await Dialogs.Info(this,
                    "winget is not available on this PC.\n\nInstall 'App Installer' from the Microsoft Store and try again, " +
                    "or download FFmpeg from gyan.dev and put ffmpeg.exe + ffprobe.exe next to DVDMaker.");
                return;
            }
            AppendLog("Installing FFmpeg via winget (Gyan.FFmpeg)…");
            var r = await Winget.InstallFFmpegAsync(line => Ui(() => AppendLog(line)), CancellationToken.None);
            AppendLog(r.ExitCode == 0 ? "FFmpeg installed." : $"winget exited with code {r.ExitCode}.");
        }
        catch (Exception ex)
        {
            AppendLog("FFmpeg install failed: " + ex.Message);
            await Dialogs.Error(this, ex.Message);
        }
        finally
        {
            SetBusy(false);
            RefreshFfmpeg();
        }
    }

    // ------------------------------------------------------------------ helpers

    private void RefreshFfmpeg()
    {
        _ffmpeg = FfmpegLocator.Locate();
        _ffBanner.IsVisible = !_ffmpeg.Found;
        if (!_ffmpeg.Found)
            _ffText.Text = FfmpegLocator.InstallInstructions();
        UpdateBuildEnabled();
    }

    private void UpdateBuildEnabled()
    {
        var ready = !string.IsNullOrWhiteSpace(_txtVideo.Text) && !string.IsNullOrWhiteSpace(_txtOut.Text);
        _btnBuild.IsEnabled = ready && !_busy;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _btnCancel.IsEnabled = busy;
        _btnInstallFf.IsEnabled = !busy;
        foreach (var c in new Control[] { _txtVideo, _txtSub, _txtOut, _rbPal, _rbNtsc, _rbAspAuto, _rbAsp43, _rbAsp169 })
            c.IsEnabled = !busy;
        if (!busy) _bar.IsIndeterminate = false;
        UpdateBuildEnabled();
    }

    private void AppendLog(string line)
    {
        _txtLog.Text += line + Environment.NewLine;
        _txtLog.CaretIndex = _txtLog.Text?.Length ?? 0;
    }

    private static void Ui(Action a) => Dispatcher.UIThread.Post(a);
}
