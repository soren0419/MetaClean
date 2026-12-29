using MetaClean;
using MetaClean.Core;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

internal static class DirectChecks
{
    internal static void Check(bool pass, string label)
    {
        if (!pass) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }

    public static void Run(string root, IEnumerable<string> sources)
    {
        foreach (var source in sources)
        {
            var ext = Path.GetExtension(source);
            var folder = Directory.CreateDirectory(Path.Combine(root, "direct", ext[1..])).FullName;
            var file = Path.Combine(folder, "同名 文档（修改版）" + ext);
            File.Copy(source, file);
            bool SingleFile() => Directory.EnumerateFileSystemEntries(folder).SequenceEqual([file]);
            var original = Documents.Inspect(file);
            void MustNotChange<T>(Action action, string label) where T : Exception
            {
                var bytes = File.ReadAllBytes(file);
                bool stopped = false;
                try { action(); }
                catch (T) { stopped = true; }
                Check(stopped && SingleFile() && File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes), label + " " + ext);
            }
            if (ext == ".docx")
            {
                using (var held = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    MustNotChange<DocumentBusyException>(() => Documents.Write(original, mode: SaveMode.Direct),
                        "direct rejects shared open");
                var attributes = File.GetAttributes(file);
                File.SetAttributes(file, attributes | FileAttributes.ReadOnly);
                try
                {
                    MustNotChange<InvalidDataException>(() => Documents.Write(original, mode: SaveMode.Direct),
                        "direct rejects read-only");
                }
                finally { File.SetAttributes(file, attributes); }
                MustNotChange<ArgumentException>(() => Documents.Write(original, mode: SaveMode.Direct, password: ""),
                    "direct rejects invalid password");
                MustNotChange<ArgumentOutOfRangeException>(() => Documents.Write(original, mode: (SaveMode)99),
                    "unknown mode cannot overwrite");
            }
            var badTitle = original with { Fields = original.Fields with { Title = "unexpected" } };
            MustNotChange<InvalidDataException>(() => Documents.Write(badTitle, "target", SaveMode.Direct),
                "failed final verification leaves input untouched, no temp");
            var first = Documents.Write(original, "新作者", SaveMode.Direct, new(360,360));
            Check(first.Mode == SaveMode.Direct && first.Path == file && first.Backup == null && SingleFile() &&
                first.Updated == Documents.Inspect(file) && first.Fields.Author == "新作者" &&
                (first.Fields.Pdf || first.Fields.EditMinutes == 360), "direct updates file in place " + ext);
            MustNotChange<DocumentChangedException>(() => Documents.Write(original, mode: SaveMode.Direct),
                "direct rejects stale preview");
            var second = Documents.Write(first.Updated!, "", SaveMode.Direct, EditTime.Clear);
            Check(second.Updated == Documents.Inspect(file) && second.Fields.Author == "" &&
                second.Fields.EditMinutes == null && SingleFile(), "direct repeat removal without side files " + ext);
            if (FileOptionsPolicy.CanHide)
            {
                var hideOnly = Documents.Write(second.Updated!, null, SaveMode.Direct, hide: true);
                Check(FileOptionsPolicy.IsHidden(file) && Documents.Inspect(file) == second.Updated &&
                    SingleFile(), "hide original only, preserve contents " + ext);
                FileOptionsPolicy.SetHidden(file, false);
                var hidden = Documents.Write(hideOnly.Updated!, "隐藏", SaveMode.Direct, hide: true);
                Check(FileOptionsPolicy.IsHidden(file) && hidden.Updated == Documents.Inspect(file) && SingleFile(),
                    "direct edit and hide " + ext);
                FileOptionsPolicy.SetHidden(file, false);
            }
            var encrypted = Documents.Write(Documents.Inspect(file), "安全", SaveMode.Direct, new(120,480),
                ProtectionChecks.ExamplePassword);
            Check(encrypted.Mode == SaveMode.Direct && encrypted.Encrypted && encrypted.Updated == null &&
                encrypted.Path == file && encrypted.Backup == null && encrypted.Fields.Author == "安全" &&
                SingleFile(), "encrypt original, no backup, no extra files " + ext);
        }
    }
}

internal static class DesktopChecks
{
    static void Check(bool pass, string label) => DirectChecks.Check(pass,label);
    static void Click(Window window, string label)
    {
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == label)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
    public static void Run(string root, string source, string pdf, string prefs, Action<Task> wait, Action<Window,string> shot)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "确认修改")).FullName;
        string path = Path.Combine(folder, "项目文档（第 2 版）_测试长文件名_年度工作总结与下半年安排_0123456789.docx");
        File.Copy(source,path);
        var before = Documents.Inspect(path);
        var window = new MainWindow(prefs);
        window.Show();
        wait(window.AddFiles([path]));
        var direct = window.FindControl<RadioButton>("Direct")!;
        var run = window.FindControl<Button>("RunButton")!;
        var hide = window.FindControl<CheckBox>("HideCopy")!;
        var status = window.FindControl<TextBlock>("Status")!;
        bool Single() => Directory.EnumerateFiles(folder).SequenceEqual([path]);
        Window Prompt()
        {
            Dispatcher.UIThread.RunJobs();
            return window.OwnedWindows.Single();
        }
        hide.IsVisible = true;
        direct.IsChecked = true;
        Check(run.Content!.ToString()!.Contains("直接修改原件") && hide.Content as string == "隐藏原件" &&
            window.FindControl<TextBlock>("SaveNote")!.Text!.Contains("不留"),"visible no-backup warning");
        shot(window,"direct");
        var cancel = window.RunBatch();
        var ask = Prompt();
        Check(ask.GetVisualDescendants().OfType<SelectableTextBlock>().Any(t => t.Text == path) &&
            ask.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text?.Contains("不生成副本或备份")==true),"confirm shows path and risk");
        shot(ask,"confirm");
        Click(ask,"取消");
        wait(cancel);
        Check(Single() && Documents.Inspect(path)==before,"cancel direct leaves original");
        var save=window.RunBatch();
        Click(Prompt(),"确认修改原件");
        wait(save);
        Check(Single() && Documents.Inspect(path).Fields.Author=="" && status.Text!.Contains("直接修改 1") &&
            !run.IsEnabled,"direct clean in UI");
        window.FindControl<ComboBox>("Duration")!.SelectedIndex=2;
        var repeat=window.RunBatch();
        Click(Prompt(),"确认修改原件");
        wait(repeat);
        var changed=Documents.Inspect(path);
        Check(Single() && changed.Fields.EditMinutes==120,"rewriting same file uses fresh preview");
        Click(window,"仅加密");
        Check(direct.IsChecked==true && run.Content!.ToString()!.Contains("加密原件"),"encryption preset retains direct mode");
        Task Encrypt()
        {
            var encrypt=window.RunBatch();
            var pass=(PasswordDialog)Prompt();
            pass.First.Text=pass.Second.Text=ProtectionChecks.ExamplePassword;
            Click(pass,"下一步");
            if (!string.IsNullOrEmpty(pass.First.Text)) throw new Exception("Password field not cleared");
            return encrypt;
        }
        var stop=Encrypt();
        shot(Prompt(),"encrypt-confirm");
        Click(Prompt(),"取消");
        wait(stop);
        Check(Single() && Documents.Inspect(path)==changed,"cancel after password entry preserves file");
        var apply=Encrypt();
        Click(Prompt(),"确认加密原件");
        wait(apply);
        Check(Single() && status.Text!.Contains("直接加密 1") && !run.IsEnabled &&
            File.ReadAllBytes(path).AsSpan().StartsWith(new byte[]{0xd0,0xcf,0x11,0xe0}),"in-place encryption reports success");
        window.FindControl<RadioButton>("Copy")!.IsChecked=true;
        Check(!run.IsEnabled,"prevent reprocessing encrypted originals");
        Click(window,"属性");
        Check(Prompt().GetVisualDescendants().OfType<SelectableTextBlock>().Any(t=>t.Text==path),"long path in details");
        Click(Prompt(),"关闭");
        Click(window,"处理范围");
        Check(Prompt().GetVisualDescendants().OfType<SelectableTextBlock>().Any(t=>t.Text?.Contains("不留副本")==true),"help includes no backup");
        Click(Prompt(),"关闭");
        window.Close();

        var dir=Directory.CreateDirectory(Path.Combine(root,"批量")).FullName;
        var files=new[]{Path.Combine(dir,"第一份.docx"),Path.Combine(dir,"第二份.pdf")};
        File.Copy(source,files[0]);
        File.Copy(pdf,files[1]);
        window=new MainWindow(prefs);
        window.Show();
        wait(window.AddFiles(files));
        Check(window.FindControl<RadioButton>("Copy")!.IsChecked==true,"restart defaults to copies");
        window.FindControl<RadioButton>("Direct")!.IsChecked=true;
        var task=window.RunBatch();
        var dialog=Prompt();
        Check(dialog.GetVisualDescendants().OfType<SelectableTextBlock>().Select(t=>t.Text).SequenceEqual(files),"batch confirmation has both originals");
        var other=Documents.Write(Documents.Inspect(files[1]),"外部更改",SaveMode.Direct);
        Click(dialog,"确认修改原件");
        wait(task);
        Check(Documents.Inspect(files[0]).Fields.Author=="" && Documents.Inspect(files[1])==other.Updated &&
            Directory.GetFiles(dir).Order().SequenceEqual(files.Order()) &&
            window.FindControl<TextBlock>("Status")!.Text!.Contains("失败或跳过 1 个"), "batch handles concurrent changes independently");
        window.Close();
    }
}
