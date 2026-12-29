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
        Custom.IsCheckedChanged += (_, _) => ResetResults();
        Replace.IsCheckedChanged += (_, _) => ResetResults();
        Author.TextChanged += (_, _) => ResetResults();
        Remember.IsCheckedChanged += (_, _) => { if (Remember.IsChecked != true) Forget(); };
        DropZone.AddHandler(DragDrop.DragOverEvent, DragOverFiles);
        DropZone.AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropZone.Background = Brushes.White);
        DropZone.AddHandler(DragDrop.DropEvent, DropFiles);
        Closing += (_, e) => { if (working) { e.Cancel = true; Status.Text = "文件正在处理，完成后即可关闭。"; } };
        Refresh();
    }

    void Forget()
    {
        try { File.Delete(preferences); }
        catch (Exception) { Status.Text = "未能清除已记住的姓名，请检查本地设置目录。"; }
    }

    void ResetResults()
    {
        if (working) return;
        foreach (var item in files) item.Result = null;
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
                : "已读取磁盘上的文件。编辑中的文档请先保存，未保存的修改不会写入副本。";
        }
        finally { Busy(false); }
    }

    void ClearClick(object? sender, RoutedEventArgs args)
    {
        files.Clear();
        Status.Text = "已清空列表，磁盘文件未改动。";
        Refresh();
    }

    void Refresh()
    {
        Empty.IsVisible = files.Count == 0;
        Clear.IsVisible = !Empty.IsVisible;
        CountText.Text = Empty.IsVisible ? "文件列表" : $"文件列表   {files.Count}";
        bool overwrite = Replace.IsChecked == true;
        SaveNote.Text = overwrite ? "原件会以「_原件备份」保存在同一文件夹。" : "副本名加上「_净签」，重名自动编号。";
        int n = files.Count(f => f.Preview != null && f.Result == null);
        RunButton.Content = (overwrite ? "备份并覆盖" : "生成副本") + (n == 0 ? "" : $"  ·  {n}");
        RunButton.IsEnabled = !working && n > 0 && (Custom.IsChecked != true || !string.IsNullOrWhiteSpace(Author.Text));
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
        if (item.Preview != null)
        {
            var info = item.Result?.Fields ?? item.Preview.Fields;
            string author = info.VisibleAuthor.Length == 0 ? "空" : info.VisibleAuthor;
            Line((item.Result == null ? "作者  " : "已保存作者  ") + author + (info.Pdf ? $"    ·    {info.Pages} 页" : $"    ·    最后保存者  {(info.Last.Length > 0 ? info.Last : "空")}"), "#536C7D", 12);
        }
        if (item.Error != null) Line(item.Error, "#B34228", 12);
        if (item.Result is { } done) Line("已复核  ·  " + (done.Backup != null ? "已备份并覆盖" : Path.GetFileName(done.Path)), "#007366", 12);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        if (item.Error != null)
        {
            var retry = new Button { Content = "重试" };
            retry.Classes.Add("flat");
            ToolTip.SetTip(retry, "重新读取此文件，不会自动写入");
            retry.Click += async (_, _) => await ReadEntries([item]);
            actions.Children.Add(retry);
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
        return text + $"关键词　{V(p.Keywords)}\n标题　{V(p.Title)}\n主题　{V(p.Subject)}";
    }

    async Task View(Entry entry)
    {
        var path = entry.Result?.Path ?? entry.Path;
        var text = entry.Error == null ? "" : entry.Error + "\n\n";
        if (entry.Error != null && entry.Error.Contains("占用"))
            text += "请先在 Word 或 WPS 中保存并关闭文档，再点击列表中的「重试」。如仍被占用，请关闭文件预览，或另存一份本地副本后添加。\n\n";
        text += entry.Path + "\n\n";
        if (entry.Result is { } r)
            text += "已保存并复核\n" + r.Path + "\n" + (r.Backup == null ? "" : "原件备份\n" + r.Backup + "\n") +
                Describe(r.Fields) + "\n\n";
        if (entry.Preview != null && entry.Result?.Backup == null) text += "原件属性\n" + Describe(entry.Preview.Fields);
        if (await Dialog("文件属性", text, "打开文件夹"))
            try { await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(Path.GetDirectoryName(path)!)); }
            catch (Exception e) { Status.Text = e.Message; }
    }

    async Task<bool> Dialog(string title, string text, string? accept = null)
    {
        var panel = new Grid { RowDefinitions = new("*,Auto"), Margin = new(23) };
        panel.Children.Add(new ScrollViewer { Content = new SelectableTextBlock { Text = text, FontSize = 14, LineHeight = 23,
            TextWrapping = TextWrapping.Wrap, Foreground = Ink("#213D4B") } });
        var win = new Window { Content = panel, Title = title, Width = 495, Height = accept == "确认覆盖" ? 252 : 442,
            MinWidth = 320, MinHeight = 200, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 12, Margin = new(0,14,0,0) };
        Grid.SetRow(actions, 1);
        panel.Children.Add(actions);
        var close = new Button { Content = accept == "确认覆盖" ? "取消" : "关闭", IsCancel = true };
        close.Click += (_, _) => win.Close(false);
        actions.Children.Add(close);
        if (accept != null)
        {
            var ok = new Button { Content = accept, Foreground = Brushes.White, Background = Ink("#00796F") };
            ok.Click += (_, _) => win.Close(true);
            actions.Children.Add(ok);
        }
        return await win.ShowDialog<bool>(this);
    }

    async void Help(object? sender, RoutedEventArgs args) =>
        await Dialog($"处理范围 · 净签 {UpdateService.Current}", """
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
        string author = Custom.IsChecked == true ? Author.Text!.Trim() : "";
        bool replace = Replace.IsChecked == true;
        var pending = files.Where(f => f.Preview != null && f.Result == null).ToArray();
        if (replace)
        {
            confirm = true;
            try
            {
                if (!await Dialog("备份并覆盖", $"即将替换 {pending.Length} 个原文件。\n\n每个原件都会以「_原件备份」另存到原文件夹。备份仍含原始个人信息，请勿一同分享。", "确认覆盖")) return;
            }
            finally { confirm = false; }
        }
        Busy(true);
        int ok = 0;
        try
        {
            foreach (var entry in pending)
            {
                Status.Text = "正在处理  " + Path.GetFileName(entry.Path);
                try
                {
                    var result = await Task.Run(() => Documents.Write(entry.Preview!, author, replace));
                    entry.Result = result;
                    entry.Error = null;
                    ok++;
                    if (replace) entry.Preview = await Task.Run(() => Documents.Inspect(entry.Path));
                }
                catch (Exception e) { entry.Error = Message(e); }
            }
            Status.Text = $"已保存并复核 {ok} 个，失败或跳过 {files.Count(x => x.Error != null)} 个。点击「属性」可打开文件夹。";
            if (ok > 0 && author.Length != 0 && Remember.IsChecked == true)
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
