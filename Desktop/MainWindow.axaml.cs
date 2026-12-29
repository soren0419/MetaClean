using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MetaClean.Core;

namespace MetaClean;

public partial class MainWindow : Window
{
    sealed class Entry(string path)
    {
        public string Path { get; } = path;
        public Preview? Preview;
        public Result? Result;
        public string? HiddenPath;
        public string? Error;
    }

    readonly List<Entry> files = [];
    readonly string preferences;
    bool working;
    bool confirm;
    static IBrush Ink(string s) => new SolidColorBrush(Color.Parse(s));

    public MainWindow() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "MetaClean", "author.txt")) { }

    public MainWindow(string preferencesPath) : this(preferencesPath, new UpdateService()) { }

    internal MainWindow(string preferencesPath, UpdateService service)
    {
        preferences = preferencesPath;
        InitializeComponent();
        VersionLabel.Text = $"MetaClean   {UpdateService.Current}";
        SetUpUpdates(service);
        try
        {
            if (File.Exists(preferences))
            {
                Author.Text = File.ReadAllText(preferences);
                Remember.IsChecked = true;
                Custom.IsChecked = true;
            }
        }
        catch (Exception) { Status.Text = "无法读取已保存的姓名。"; }
        HideCopy.IsVisible = FileOptionsPolicy.CanHide;
        HideCopy.IsCheckedChanged += (_, _) => ResetResults();
        Protect.IsCheckedChanged += (_, _) => ResetResults();
        Keep.IsCheckedChanged += (_, _) => ResetResults();
        Duration.SelectionChanged += (_, _) => ResetResults();
        Lower.TextChanged += (_, _) => ResetResults();
        Upper.TextChanged += (_, _) => ResetResults();
        Custom.IsCheckedChanged += (_, _) => ResetResults();
        Copy.IsCheckedChanged += (_, _) => ResetResults();
        Direct.IsCheckedChanged += (_, _) => ResetResults();
        Replace.IsCheckedChanged += (_, _) => ResetResults();
        Author.TextChanged += (_, _) => ResetResults();
        Remember.IsCheckedChanged += (_, _) => { if (Remember.IsChecked != true) Forget(); };
        DropZone.AddHandler(DragDrop.DragOverEvent, DragOverFiles);
        DropZone.AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropZone.Background = Brushes.White);
        DropZone.AddHandler(DragDrop.DropEvent, DropFiles);
        Closing += (_, e) => { if (working) { e.Cancel = true; Status.Text = "文件正在处理，完成后即可关闭。"; } };
        Refresh();
    }

    void EncryptOnlyClick(object? sender, RoutedEventArgs args)
    {
        Keep.IsChecked = true;
        Duration.SelectedIndex = 0;
        HideCopy.IsChecked = false;
        Protect.IsChecked = true;
        Status.Text = "已选择仅加密。原有个人属性和编辑时长将保留。";
    }

    EditTime? TimeSelection(out bool valid)
    {
        valid = true;
        var mode = Duration.SelectedIndex;
        if (mode < 1) return null;
        if (mode == 1) return EditTime.Clear;
        valid = int.TryParse(Lower.Text, out int lower) && lower is >= 0 and <= EditTime.Limit;
        int upper = lower;
        if (mode == 3)
            valid = valid && int.TryParse(Upper.Text, out upper) && upper >= lower && upper <= EditTime.Limit;
        return valid ? new(lower, upper) : null;
    }

    bool Eligible(Entry file) => file.Preview != null && file.Result == null &&
        (Keep.IsChecked != true || Protect.IsChecked == true || HideCopy.IsChecked == true ||
         (!file.Preview.Fields.Pdf && Duration.SelectedIndex > 0));

    void Forget()
    {
        try { File.Delete(preferences); }
        catch (Exception) { Status.Text = "未能清除已记住的姓名，请检查本地设置目录。"; }
    }

    void ResetResults()
    {
        if (working) return;
        foreach (var item in files)
            if (item.Result is not { Mode: SaveMode.Direct, Encrypted: true }) item.Result = null;
        Refresh();
    }

    void DragOverFiles(object? sender, DragEventArgs e)
    {
        e.DragEffects = !working && e.DataTransfer.TryGetFiles() != null ? DragDropEffects.Copy : DragDropEffects.None;
        DropZone.Background = e.DragEffects == DragDropEffects.None ? Brushes.White : Ink("#DFF4EC");
        e.Handled = true;
    }

    async void DropFiles(object? sender, DragEventArgs e)
    {
        DropZone.Background = Brushes.White;
        e.Handled = true;
        var items = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().Select(i => i.TryGetLocalPath()).OfType<string>().ToList();
        if (items is { Count: > 0 }) await AddFiles(items);
        else Status.Text = "请拖入本地文件。";
    }

    async void Pick(object? sender, RoutedEventArgs args)
    {
        if (working) return;
        try
        {
            var items = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                Title = "选择文档", AllowMultiple = true, FileTypeFilter = [new FilePickerFileType("Office 和 PDF") {
                    Patterns = ["*.docx", "*.xlsx", "*.pptx", "*.pdf"],
                    AppleUniformTypeIdentifiers = ["org.openxmlformats.wordprocessingml.document",
                        "org.openxmlformats.spreadsheetml.sheet", "org.openxmlformats.presentationml.presentation", "com.adobe.pdf"]
                }, FilePickerFileTypes.All]
            });
            await AddFiles(items.Select(x => x.TryGetLocalPath()).OfType<string>());
        }
        catch (Exception e) { Status.Text = e.Message; }
    }

    static string Message(Exception ex) => ex switch {
        DocumentBusyException or DocumentChangedException => ex.Message,
        IOException e when Documents.IsBusy(e) => "文件正在被占用。请保存并关闭文档后点「重试」。",
        FileNotFoundException or DirectoryNotFoundException => "未找到文件。请确认文件还在原位置，或重新选择文件。",
        UnauthorizedAccessException => "没有访问权限。请将文档另存到可读写的文件夹后重新添加。",
        PathTooLongException => "文件路径过长。请缩短文件名或移至上级文件夹。",
        InvalidDataException or IOException or ArgumentException => ex.Message,
        System.Xml.XmlException => "属性 XML 损坏或不受支持。",
        PdfSharp.Pdf.IO.PdfReaderException => "PDF 已加密、损坏或不受支持。",
        _ => "处理失败，原件未改动。请检查文档是否完整。"
    };

    void Busy(bool value)
    {
        working = value;
        Workspace.IsEnabled = !value;
        UpdateButton.IsEnabled = !value;
        Refresh();
    }

    public async Task AddFiles(IEnumerable<string> paths)
    {
        if (working) return;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var existing = files.ToDictionary(f => f.Path, comparer);
        var pending = new List<Entry>();
        foreach (var path in paths.Distinct(comparer))
        {
            if (!existing.TryGetValue(path, out var entry))
            {
                entry = new Entry(path);
                files.Add(entry);
            }
            else if (entry.Error == null) continue;
            pending.Add(entry);
        }
        if (pending.Count == 0) return;
        await ReadEntries(pending);
    }

    async Task ReadEntries(List<Entry> pending)
    {
        if (working) return;
        Busy(true);
        try
        {
            foreach (var item in pending)
            {
                Status.Text = "正在读取  " + Path.GetFileName(item.Path);
                item.Preview = null;
                item.Error = null;
                item.Result = null;
                try { item.Preview = await Task.Run(() => Documents.Inspect(item.Path)); }
                catch (Exception e) { item.Error = Message(e); }
            }
            int failed = files.Count(x => x.Error != null);
            Status.Text = failed > 0
                ? $"有 {failed} 个文件未处理。请查看提示，解决后点「重试」。"
                : "已读取磁盘上的文件。修改原件前，请先保存并关闭正在编辑的文档。";
        }
        finally { Busy(false); }
    }

    void ClearClick(object? sender, RoutedEventArgs args)
    {
        files.Clear();
        Status.Text = "已清空列表，磁盘文件未改动。";
        Refresh();
    }

    SaveMode SelectedMode => Direct.IsChecked == true ? SaveMode.Direct :
        Replace.IsChecked == true ? SaveMode.WithBackup : SaveMode.Copy;

    void Refresh()
    {
        Empty.IsVisible = files.Count == 0;
        Clear.IsVisible = !Empty.IsVisible;
        CountText.Text = Empty.IsVisible ? "文件列表" : $"文件列表   {files.Count}";
        bool protect = Protect.IsChecked == true;
        bool hide = HideCopy.IsChecked == true;
        Replace.IsEnabled = !protect && !hide;
        if (!Replace.IsEnabled && Replace.IsChecked == true) Copy.IsChecked = true;
        bool overwrite = SelectedMode == SaveMode.WithBackup;
        bool direct = SelectedMode == SaveMode.Direct;
        HideCopy.Content = direct ? "隐藏原件" : "隐藏生成的副本";
        var time = TimeSelection(out bool valid);
        bool range = Duration.SelectedIndex == 3;
        Times.IsVisible = Duration.SelectedIndex >= 2;
        Upper.IsVisible = Through.IsVisible = range;
        Grid.SetColumnSpan(Lower, range ? 1 : 3);
        TimeHint.IsVisible = Duration.SelectedIndex > 0;
        TimeHint.Foreground = Ink(valid ? "#607686" : "#B34228");
        TimeHint.Text = !valid ? "请输入 0 至 5256000 的整数，上限不能小于下限。" :
            range ? "逐份随机取值，只改时长属性。" :
            Duration.SelectedIndex == 2 ? EditTime.Display(time?.Minimum) : "删除总编辑时长，部分软件可能显示 0。";
        SaveNote.Foreground = Ink(direct ? "#9F411C" : "#607686");
        SaveNote.Text = direct ? (protect ? "原件将加密，不留备份。请牢记密码。" :
                hide ? "原件将隐藏，不留副本或备份。" : "保留文件名和位置，不留副本或备份。") :
            hide ? "副本在原文件夹中隐藏。可点「取消隐藏」恢复显示。" :
            protect ? "只加密副本，原件仍可直接打开。" :
            overwrite ? "备份保存在原文件夹，保留原始信息。" : "在原文件夹另存，文件名加「_净签」。";
        int n = files.Count(Eligible);
        RunButton.Content = (direct ? (protect ? "加密原件…" : "直接修改原件…") :
            protect ? "设置密码并加密…" : overwrite ? "备份并覆盖" : "生成副本") +
            (n == 0 ? "" : $"  ·  {n}");
        RunButton.IsEnabled = !working && valid && n > 0 &&
            (Custom.IsChecked != true || !string.IsNullOrWhiteSpace(Author.Text));
        if (Keep.IsChecked == true && !protect && !hide && Duration.SelectedIndex <= 0)
            SaveNote.Text = "请设置时长、打开密码或隐藏副本。";
        else if (!direct && Keep.IsChecked == true && !protect && !hide && files.Any(f => f.Preview?.Fields.Pdf == true))
            SaveNote.Text = "仅修改时长时会跳过 PDF。";
        Rows.Children.Clear();
        foreach (var entry in files) Rows.Children.Add(Row(entry));
    }

    Control Row(Entry item)
    {
        string ext = Path.GetExtension(item.Path).TrimStart('.').ToUpperInvariant();
        var (bg, fg) = ext switch {
            "DOCX" => ("#E8F0FC", "#295FA8"), "PPTX" => ("#FFF0E8", "#A74C19"),
            "XLSX" => ("#E6F6EE", "#12724D"), "PDF" => ("#FEECEB", "#B43536"),
            _ => ("#EDF1F4", "#586A77")
        };
        var grid = new Grid { ColumnDefinitions = new("Auto,*,Auto,Auto") };
        var tile = new Border { Width = 48, Height = 46, Background = Ink(bg), CornerRadius = new(8),
            Child = new TextBlock { Text = ext.Length > 4 ? "?" : ext, FontSize = 12, FontWeight = FontWeight.Bold,
                Foreground = Ink(fg), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center } };
        grid.Children.Add(tile);
        var block = new StackPanel { Margin = new(11,0,4,0), Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(block, 1);
        grid.Children.Add(block);
        void Line(string text, string color, int size)
        {
            var label = new TextBlock { Text = text, Foreground = Ink(color), FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(label, text);
            block.Children.Add(label);
        }
        Line(Path.GetFileName(item.Path), "#183647", 14);
        if ((item.Result?.Fields ?? item.Preview?.Fields) is { } info)
        {
            string author = info.VisibleAuthor.Length == 0 ? "空" : info.VisibleAuthor;
            Line((item.Result == null ? "作者  " : "已保存作者  ") + author + (info.Pdf ? $"    ·    {info.Pages} 页" : $"    ·    最后保存者  {(info.Last.Length > 0 ? info.Last : "空")}"), "#536C7D", 12);
        }
        if ((item.Result?.Fields ?? item.Preview?.Fields) is { Pdf: false } office &&
            (office.EditMinutes != null || Duration.SelectedIndex > 0))
            Line("总编辑时长  " + EditTime.Display(office.EditMinutes), "#536C7D", 12);
        if (item.Error != null) Line(item.Error, "#B34228", 12);
        if (item.Result is { } done)
        {
            var label = done.Mode switch {
                SaveMode.Direct => done.Encrypted ? "原件已加密  ·  无备份" : "原件已修改  ·  无备份",
                SaveMode.WithBackup => "已备份并覆盖",
                _ => (done.Encrypted ? "已加密  ·  " : "已复核  ·  ") + Path.GetFileName(done.Path)
            };
            Line(label, "#007366", 12);
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        if (item.Error != null)
        {
            var retry = new Button { Content = "重试" };
            retry.Classes.Add("flat");
            ToolTip.SetTip(retry, "重新读取此文件，不会自动写入");
            retry.Click += async (_, _) => await ReadEntries([item]);
            actions.Children.Add(retry);
        }
        if (item.HiddenPath is { } hiddenPath)
        {
            var reveal = new Button { Content = "取消隐藏" };
            reveal.Classes.Add("flat");
            reveal.Click += (_, _) =>
            {
                try
                {
                    FileOptionsPolicy.SetHidden(hiddenPath, false);
                    item.HiddenPath = null;
                    if (item.Result is { } r && r.Path == hiddenPath)
                        item.Result = r with { Hidden = false };
                    Status.Text = "文件已在文件夹中显示。";
                    Refresh();
                }
                catch (Exception e) { Status.Text = Message(e); }
            };
            actions.Children.Add(reveal);
        }
        var action = new Button { Content = item.Error != null ? "详情" : "属性" };
        action.Classes.Add("flat");
        action.Click += async (_, _) => await View(item);
        actions.Children.Add(action);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        var remove = new Button { Content = "×", FontSize = 18, Foreground = Ink("#647C8B") };
        remove.Classes.Add("flat");
        ToolTip.SetTip(remove, "从列表移除");
        remove.Click += (_, _) => { files.Remove(item); Status.Text = "已从列表移除。"; Refresh(); };
        Grid.SetColumn(remove, 3);
        grid.Children.Add(remove);
        return new Border { Child = grid, CornerRadius = new(9), Padding = new(10,12), Background = Ink("#F5F8FA") };
    }

    static string Describe(Properties p)
    {
        static string V(string s) => s.Length == 0 ? "（空）" : s;
        string text = $"作者　{V(p.Author)}\n";
        text += p.Pdf ? $"XMP 作者　{V(p.XmpAuthor)}\n页数　{p.Pages}\n" :
            $"最后保存者　{V(p.Last)}\n公司　{V(p.Company)}\n管理者　{V(p.Manager)}\n备注　{V(p.Notes)}\n";
        if (!p.Pdf) text += $"总编辑时长　{EditTime.Display(p.EditMinutes)}\n";
        return text + $"关键词　{V(p.Keywords)}\n标题　{V(p.Title)}\n主题　{V(p.Subject)}";
    }

    async Task View(Entry entry)
    {
        var path = entry.Result?.Path ?? entry.Path;
        var text = entry.Error == null ? "" : entry.Error + "\n\n";
        if (entry.Error != null && entry.Error.Contains("占用"))
            text += "请先在 Word 或 WPS 中保存并关闭文档，再点击列表中的「重试」。如仍被占用，请关闭文件预览，或另存一份本地副本后添加。\n\n";
        if (entry.Result == null || entry.Result.Mode == SaveMode.Copy) text += entry.Path + "\n\n";
        if (entry.Result is { } r)
            text += (r.Encrypted ? "已验证打开密码\n" : "已保存并复核\n") +
                (r.Mode == SaveMode.Direct ? "已直接修改原件，无副本或备份。\n" : "") +
                (r.Hidden ? "此文件已隐藏，可返回列表取消隐藏。\n" : "") + r.Path + "\n" + (r.Backup == null ? "" : "原件备份\n" + r.Backup + "\n") +
                Describe(r.Fields) + "\n\n";
        if (entry.Preview != null && (entry.Result == null || entry.Result.Mode == SaveMode.Copy)) text += "原件属性\n" + Describe(entry.Preview.Fields);
        if (await Dialog("文件属性", text, "打开文件夹"))
            try { await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(Path.GetDirectoryName(path)!)); }
            catch (Exception e) { Status.Text = e.Message; }
    }

    static ScrollViewer ReadableLines(string text)
    {
        // Keep paths separate from wrapping prose, even in long multilingual messages.
        var lines = new StackPanel { Spacing = 3 };
        foreach (string line in text.Split('\n'))
        {
            if (string.IsNullOrEmpty(line)) { lines.Children.Add(new Border { Height = 8 }); continue; }
            if (Path.IsPathFullyQualified(line))
            {
                lines.Children.Add(new ScrollViewer {
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                    Content = new SelectableTextBlock { Text = line, FontSize = 13, TextWrapping = TextWrapping.NoWrap,
                        Foreground = Ink("#536C7D") }
                });
                continue;
            }
            lines.Children.Add(new SelectableTextBlock { Text = line, FontSize = 14, LineHeight = 22,
                TextWrapping = TextWrapping.Wrap, MaxLines = 512, Foreground = Ink("#213D4B") });
        }
        return new ScrollViewer { Content = lines };
    }

    async Task<bool> Dialog(string title, string text, string? accept = null, string[]? originals = null)
    {
        bool direct = originals != null;
        var panel = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new(22) };
        Control content;
        if (originals != null)
        {
            var head = new StackPanel { Spacing = 8, Margin = new(0,0,0,12) };
            head.Children.Add(new TextBlock { Text = $"直接修改 {originals.Length} 个原件？",
                FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = Ink("#183647") });
            var warning = new StackPanel { Spacing = 3 };
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                warning.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap, MaxLines = 5,
                    FontSize = 13, LineHeight = 20, Foreground = Ink("#8A391C") });
            head.Children.Add(new Border { Child = warning, Background = Ink("#FFF3E9"),
                CornerRadius = new(8), Padding = new(12,10) });
            panel.Children.Add(head);
            var list = new StackPanel { Spacing = 12 };
            foreach (var path in originals)
            {
                var item = new StackPanel { Spacing = 4 };
                item.Children.Add(new TextBlock { Text = Path.GetFileName(path), TextWrapping = TextWrapping.NoWrap,
                    FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Ink("#193342") });
                item.Children.Add(new SelectableTextBlock { Text = path, TextWrapping = TextWrapping.NoWrap,
                    FontSize = 12, Foreground = Ink("#536C7D") });
                list.Children.Add(item);
            }
            content = new ScrollViewer { Content = list,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        }
        else content = ReadableLines(text);
        Grid.SetRow(content, 1);
        panel.Children.Add(content);
        var win = new Window { Content = panel, Title = title, Width = direct ? 510 : 495,
            Height = direct ? (originals!.Length > 1 ? 426 : 320) : accept == "确认覆盖" ? 252 : 442,
            MinWidth = direct ? 450 : 320, MinHeight = direct ? 310 : 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 12, Margin = new(0,14,0,0) };
        Grid.SetRow(actions, 2);
        panel.Children.Add(actions);
        var close = new Button { Content = direct || accept == "确认覆盖" ? "取消" : "关闭", IsCancel = true };
        close.Click += (_, _) => win.Close(false);
        if (direct) win.Opened += (_, _) => close.Focus();
        actions.Children.Add(close);
        if (accept != null)
        {
            var ok = new Button { Content = accept, Foreground = Brushes.White, Background = Ink(direct ? "#A73C21" : "#00796F") };
            ok.Click += (_, _) => win.Close(true);
            actions.Children.Add(ok);
        }
        return await win.ShowDialog<bool>(this);
    }

    async void Help(object? sender, RoutedEventArgs args) =>
        await Dialog($"处理范围 · 净签 {UpdateService.Current}", """
            保存方式
            「另存副本」保留原件。「备份后覆盖」会另外保留原始文档。选择「直接修改原件（不备份）」并确认后，文件名与位置不变，不留副本或备份。请先保存并关闭文档。批量处理时逐个保存，无法一键撤销。

            打开密码
            点击「仅加密」可保留个人属性和时长。也可选好作者、时长，再勾选「设置打开密码」。每批使用同一密码。直接加密原件后需凭密码打开，净签不保存密码，也无法代为找回。

            总编辑时长
            仅修改 Office 的时长属性，不改变编辑历史。部分软件不显示该值，或会在下次保存时改写。PDF 跳过时长设置。

            隐藏文件
            按保存方式隐藏原件或副本。可点「取消隐藏」，也可用系统的显示隐藏文件功能找到它。隐藏不会限制读取。加密或隐藏时「备份后覆盖」不可用。

            联网更新
            点击「检查更新」或开启启动检查时，净签会连接项目的 GitHub 发布页。只查询正式版，不上传文档、作者或密码。下载由你发起，核对大小和 SHA-256 后保存到指定目录，再由你解压替换程序。

            文件占用
            允许共享读取时可以从磁盘上的已保存版本生成副本。独占锁定时请保存并关闭文档，再点「重试」。覆盖前请先退出编辑。

            Office 文档
            清除作者、最后保存者、公司、管理者、备注和关键词。指定作者时，作者与最后保存者将写入同一姓名。

            PDF 文档
            处理文档信息和 XMP 中的作者、关键词。PDF 会重新保存，生成软件标记可能变化。请勿用于需保持签名或归档一致性的文件。

            未覆盖的内容
            标题、主题、正文、修订、批注、图片、自定义属性、云端版本及文件系统信息仍可能包含个人资料。再次编辑可能写回用户名。

            保存设置
            勾选记住作者后，成功处理时在当前用户目录保存姓名明文。取消勾选即可删除。备份保留原有属性，分享时请选处理后的文件。
            """);

    async void RunClick(object? sender, RoutedEventArgs args) => await RunBatch();

    public async Task RunBatch()
    {
        if (working || confirm || !RunButton.IsEnabled) return;
        string? author = Keep.IsChecked == true ? null : Custom.IsChecked == true ? Author.Text!.Trim() : "";
        var mode = SelectedMode;
        bool direct = mode == SaveMode.Direct;
        bool hide = HideCopy.IsChecked == true;
        var editing = TimeSelection(out bool valid);
        if (!valid) return;
        var pending = files.Where(Eligible).ToArray();
        if (pending.Length == 0) return;
        string? password = null;
        confirm = true;
        try
        {
            if (Protect.IsChecked == true)
            {
                password = await new PasswordDialog(pending.Length, direct).ShowDialog<string?>(this);
                if (password == null) return;
            }
            if (direct)
            {
                var message = "文件名和位置不变。不生成副本或备份，修改后无法撤销。\n" +
                    (password == null ? "" : "原件将加密。忘记密码可能无法再打开文件。\n") +
                    (hide ? "原件会在文件夹中隐藏，可在列表中取消隐藏。\n" : "") +
                    (pending.Length > 1 ? "逐个保存，单个文件失败不会撤销其他文件的修改。" : "");
                if (!await Dialog("确认直接修改原件", message, password == null ? "确认修改原件" : "确认加密原件",
                    pending.Select(item => item.Path).ToArray())) return;
            }
            else if (mode == SaveMode.WithBackup)
            {
                if (!await Dialog("备份并覆盖", $"即将替换 {pending.Length} 个原文件。\n\n每个原件都会以「_原件备份」另存到同一文件夹。备份仍含原始个人信息，请勿一同分享。", "确认覆盖")) return;
            }
        }
        finally { confirm = false; }
        Busy(true);
        int ok = 0;
        try
        {
            foreach (var entry in pending)
            {
                Status.Text = "正在处理  " + Path.GetFileName(entry.Path);
                try
                {
                    var result = await Task.Run(() => Documents.Write(entry.Preview!, author, mode, editing, password, hide));
                    entry.Result = result;
                    entry.Error = null;
                    if (result.Hidden) entry.HiddenPath = result.Path;
                    if (mode != SaveMode.Copy) entry.Preview = result.Updated;
                    ok++;
                }
                catch (Exception e) { entry.Error = Message(e); }
            }
            int skipped = files.Count(x => x.Result == null);
            if (direct)
            {
                string action = password == null ? "修改" : "加密";
                Status.Text = $"已直接{action} {ok} 个原件，失败或跳过 {skipped} 个。未生成副本或备份。";
            }
            else if (ok > 0 && password != null)
                Status.Text = $"已加密并复核 {ok} 个，失败或跳过 {skipped} 个。请只分享加密副本。";
            else
                Status.Text = $"已保存并复核 {ok} 个，失败或跳过 {skipped} 个。点击「属性」可打开文件夹。";
            if (editing != null && files.Any(f => (f.Result?.Fields ?? f.Preview?.Fields)?.Pdf == true))
                Status.Text += " PDF 不处理时长。";
            if (ok > 0 && !string.IsNullOrEmpty(author) && Remember.IsChecked == true)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(preferences)!);
                    File.WriteAllText(preferences, author);
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(preferences, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception) { Status.Text += " 未能记住姓名。"; }
            }
        }
        finally { Busy(false); }
    }
}
