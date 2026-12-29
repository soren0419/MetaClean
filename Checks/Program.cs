using System.IO.Compression;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MetaClean;
using MetaClean.Core;
using PdfSharp.Pdf;

void Assert(bool ok, string label)
{
    if (!ok) throw new Exception("Failed: " + label);
    Console.WriteLine("PASS " + label);
}

void Rejected(Action test, string label)
{
    try { test(); }
    catch (Exception) { Console.WriteLine("PASS " + label); return; }
    throw new Exception("Should have rejected: " + label);
}

var dir = Directory.CreateTempSubdirectory("MetaClean-checks-").FullName;
try
{
    string Fixture(string ext, bool missing = false, bool signed = false)
    {
        var p = Path.Combine(dir, (signed ? "签名" : missing ? "无属性" : "文档") + ext);
        using var z = ZipFile.Open(p, ZipArchiveMode.Create);
        void Add(string name, string content)
        {
            using var writer = new StreamWriter(z.CreateEntry(name).Open());
            writer.Write(content);
        }
        string main = ext switch { ".docx" => "word/document.xml", ".xlsx" => "xl/workbook.xml", _ => "ppt/presentation.xml" };
        Add(main, "<data>不可改变 &amp; hello</data>");
        Add("[Content_Types].xml", "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'/>");
        Add("_rels/.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>" +
            (missing ? "" : "<Relationship Id='r1' Type='a/core-properties' Target='docProps/core.xml'/>") +
            "<Relationship Id='r2' Type='b/extended-properties' Target='/docProps/app.xml'/></Relationships>");
        if (!missing)
            Add("docProps/core.xml", """
            <cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/">
            <dc:creator>Old</dc:creator><dc:title>Title</dc:title><dc:description>private</dc:description><cp:lastModifiedBy>Last</cp:lastModifiedBy><cp:keywords>tag</cp:keywords>
            </cp:coreProperties>
            """);
        Add("docProps/app.xml", "<Properties><Company>Old</Company><Manager>Manager</Manager></Properties>");
        if (signed) Add("_xmlsignatures/sig1.xml", "<Signature/>");
        return p;
    }
    var docs = new[] { Fixture(".docx"), Fixture(".xlsx"), Fixture(".pptx") };
    string target = "清风 & <River>";
    var sourceDoc = docs[0];
    var initial = Documents.Inspect(sourceDoc);
    using (var editor = File.Open(sourceDoc, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
    {
        if (OperatingSystem.IsWindows())
            Rejected(() => File.Open(sourceDoc, FileMode.Open, FileAccess.Read, FileShare.Read).Dispose(),
                "reproduce previous Windows sharing violation");
        var opened = Documents.Inspect(sourceDoc);
        var snapshot = Documents.Write(opened, target);
        Assert(opened == initial && snapshot.Fields.Author == target, "read and copy during shared editing");
        try
        {
            Documents.Write(opened, mode: SaveMode.WithBackup);
            throw new Exception("Overwrote an open document");
        }
        catch (DocumentBusyException e) { Assert(e.Message.Contains("无法覆盖"), "preserve open original"); }
    }
    Assert(Documents.Inspect(sourceDoc) == initial, "source unchanged after shared copy");
    using (var locked = File.Open(sourceDoc, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        try
        {
            Documents.Inspect(sourceDoc);
            throw new Exception("Exclusive lock ignored");
        }
        catch (DocumentBusyException e) { Assert(e.Message.Contains("重试"), "localized exclusive-lock message"); }
    }
    using (var transient = File.Open(sourceDoc, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        var unlock = Task.Run(() => { Thread.Sleep(100); transient.Dispose(); });
        Assert(Documents.Inspect(sourceDoc) == initial, "automatic retry after temporary lock");
        unlock.GetAwaiter().GetResult();
    }
    var changed = Path.Combine(dir, "正在编辑.docx");
    File.Copy(sourceDoc, changed);
    var prior = Documents.Inspect(changed);
    File.Copy(docs[1], changed, true);
    try
    {
        Documents.Write(prior);
        throw new Exception("Stale preview used");
    }
    catch (DocumentChangedException)
    {
        Assert(!File.Exists(Path.Combine(dir, "正在编辑_净签.docx")), "reject stale copy");
    }
    foreach (var p in docs)
    {
        var input = Documents.Inspect(p);
        var clean = Documents.Write(input);
        var copy = Documents.Write(input, target);
        Assert(input.Fields.Company == "Old" && clean.Fields == new Properties("", Title: "Title")
            && copy.Fields == new Properties(target, target, Title: "Title") && clean.Path != copy.Path &&
            input == Documents.Inspect(p), "clear + set + collision + original " + Path.GetExtension(p));
    }
    var extra = Documents.Inspect(Fixture(".docx", true));
    var replaced = Documents.Write(extra, target, SaveMode.WithBackup);
    Assert(replaced.Path == extra.Path && replaced.Fields.Last == target &&
        Documents.Inspect(replaced.Backup!).Digest == extra.Digest, "missing properties + backup");
    Rejected(() => Documents.Write(extra, "", SaveMode.WithBackup), "changed original");
    Rejected(() => Documents.Inspect(Fixture(".docx", signed:true)), "signed Office");
    var bad = Path.Combine(dir,"broken.docx");
    File.WriteAllText(bad, "Invalid");
    Rejected(() => Documents.Inspect(bad), "damaged input");

    var pdf = Path.Combine(dir, "讲义.pdf");
    using (var d = new PdfDocument())
    {
        d.AddPage();
        d.Info.Author = "Old";
        d.Info.Title = "Test";
        d.Info.Keywords = "Private";
        d.Save(pdf);
    }
    var source = Documents.Inspect(pdf);
    var first = Documents.Write(source, target);
    var cleared = Documents.Write(Documents.Inspect(first.Path));
    Assert(first.Fields.XmpAuthor == target && cleared.Fields.Author == "" && cleared.Fields.XmpAuthor == "" &&
        !Encoding.Latin1.GetString(File.ReadAllBytes(first.Path)).Contains("Old"), "PDF round-trip + XMP");
    ProtectionChecks.Check(dir, docs, pdf);
    DirectChecks.Run(dir, docs.Append(pdf));
    Assert(!Directory.EnumerateFiles(dir, "*metaclean-*", SearchOption.AllDirectories).Any(), "no temporary files");

    if (args.Length > 0)
    {
        var folder = Path.GetFullPath(args[0]);
        var samples = Directory.GetFiles(folder).Where(p => !p.Contains("_净签") && Documents.Supports(p)).Order().ToArray();
        foreach (var p in samples)
        {
            var sample = Documents.Inspect(p);
            Console.WriteLine("External fixture: " + sample.Fields);
            Documents.Write(sample);
            Documents.Write(sample, target);
            if (args.Contains("--protect-fixtures"))
            {
                Documents.Write(sample, null, password: ProtectionChecks.ExamplePassword);
                Documents.Write(sample, target, editing: new(150,450), password: ProtectionChecks.ExamplePassword);
                Documents.Write(sample, "", editing: EditTime.Clear, password: ProtectionChecks.ExamplePassword);
            }
        }
        docs = samples;
    }
    AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions {
        UseHeadlessDrawing = false }).SetupWithoutStarting();
    var prefs = Path.Combine(dir, "remember.txt");
    var window = new MainWindow(prefs);
    window.Show();
    void Capture(string name)
    {
        Dispatcher.UIThread.RunJobs();
        if (args.Length < 2) return;
        using var image = window.CaptureRenderedFrame() ?? throw new Exception("No frame");
        image.Save(Path.Combine(args[1], name + ".png"));
    }
    Capture("empty");
    void Wait(Task task)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!task.IsCompleted) { timeout.Token.ThrowIfCancellationRequested(); Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        task.GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
    }
    using (var blocker = File.Open(docs[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        Wait(window.AddFiles([docs[0]]));
        Assert(!window.FindControl<Button>("RunButton")!.IsEnabled, "locked file cannot be processed");
        Capture("busy");
    }
    var retry = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "重试");
    retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    async Task UntilReady()
    {
        while (!window.FindControl<Grid>("Workspace")!.IsEnabled) await Task.Delay(5);
    }
    Wait(UntilReady());
    Assert(window.FindControl<Button>("RunButton")!.IsEnabled, "retry in place after release");
    using (var blocker = File.Open(docs[1], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Wait(window.AddFiles([docs[1]]));
    Wait(window.AddFiles(docs.Concat(docs)));
    Assert(!window.GetVisualDescendants().OfType<Button>().Any(b => b.Content as string == "重试"), "re-add failed item");
    Assert(window.FindControl<StackPanel>("Rows")!.Children.Count == docs.Length, "desktop import + deduplication");
    window.FindControl<RadioButton>("Custom")!.IsChecked = true;
    window.FindControl<TextBox>("Author")!.Text = "示例作者";
    window.FindControl<CheckBox>("Remember")!.IsChecked = true;
    Capture("preview");
    Wait(window.RunBatch());
    Capture("done");
    Assert(window.FindControl<TextBlock>("Status")!.Text!.StartsWith($"已保存并复核 {docs.Length} 个"), "desktop batch");
    var again = new MainWindow(prefs);
    Assert(again.FindControl<TextBox>("Author")!.Text == "示例作者" && again.FindControl<RadioButton>("Copy")!.IsChecked == true, "settings + default copy");
    again.FindControl<CheckBox>("Remember")!.IsChecked = false;
    Assert(!File.Exists(prefs), "forget author");
    window.Close();
    var securedWindow = new MainWindow(prefs);
    securedWindow.Show();
    Wait(securedWindow.AddFiles([Path.Combine(dir, "新文档.docx")]));
    var button = securedWindow.FindControl<Button>("RunButton")!;
    var keep = securedWindow.FindControl<RadioButton>("Keep")!;
    var protect = securedWindow.FindControl<CheckBox>("Protect")!;
    var duration = securedWindow.FindControl<ComboBox>("Duration")!;
    var replaceControl = securedWindow.FindControl<RadioButton>("Replace")!;
    var hide = securedWindow.FindControl<CheckBox>("HideCopy")!;
    keep.IsChecked = true;
    Dispatcher.UIThread.RunJobs();
    Assert(!button.IsEnabled, "prevent empty operation");
    duration.SelectedIndex = 3;
    securedWindow.FindControl<TextBox>("Lower")!.Text = "200";
    var upper = securedWindow.FindControl<TextBox>("Upper")!;
    upper.Text = "75";
    Dispatcher.UIThread.RunJobs();
    Assert(!button.IsEnabled, "reject inverted interval");
    upper.Text = "300";
    Dispatcher.UIThread.RunJobs();
    Assert(button.IsEnabled, "enable valid interval");
    replaceControl.IsChecked = true;
    hide.IsChecked = true;
    Assert(!replaceControl.IsEnabled && securedWindow.FindControl<RadioButton>("Copy")!.IsChecked == true,
        "hidden copy overrides replace");
    hide.IsChecked = false;
    replaceControl.IsChecked = true;
    securedWindow.FindControl<Button>("EncryptOnly")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    Dispatcher.UIThread.RunJobs();
    Assert(keep.IsChecked == true && protect.IsChecked == true && !replaceControl.IsEnabled &&
        duration.SelectedIndex == 0 && button.IsEnabled, "encrypt-only preset");
    var cancelled = securedWindow.RunBatch();
    Dispatcher.UIThread.RunJobs();
    var prompt = securedWindow.OwnedWindows.OfType<PasswordDialog>().Single();
    prompt.Close(null);
    Wait(cancelled);
    Assert(!Directory.EnumerateFiles(dir,"新文档_净签_已加密*").Any(),"cancel leaves no output");
    var task = securedWindow.RunBatch();
    Dispatcher.UIThread.RunJobs();
    prompt = securedWindow.OwnedWindows.OfType<PasswordDialog>().Single();
    prompt.First.Text = ProtectionChecks.ExamplePassword;
    prompt.Second.Text = "does not match";
    Dispatcher.UIThread.RunJobs();
    Assert(!prompt.Save.IsEnabled && prompt.First.PasswordChar != '\0' && !prompt.First.RevealPassword, "mask passwords and reject mismatch");
    prompt.Second.Text = prompt.First.Text;
    Dispatcher.UIThread.RunJobs();
    Assert(prompt.Save.IsEnabled, "password confirmation");
    if (args.Length >= 2)
    {
        using var frame = prompt.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(args[1],"password.png"));
    }
    prompt.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    Wait(task);
    Assert(string.IsNullOrEmpty(prompt.First.Text) && string.IsNullOrEmpty(prompt.Second.Text) &&
        Directory.EnumerateFiles(dir,"新文档_净签_已加密*").Count()==1 && !File.Exists(prefs) &&
        securedWindow.FindControl<TextBlock>("Status")!.Text!.StartsWith("已加密并复核 1 个"),"UI encrypt and clear passwords");
    if (args.Length >= 2)
    {
        hide.IsVisible = true; // Preview both desktop-only options on a headless test runner.
        Dispatcher.UIThread.RunJobs();
        using var frame = securedWindow.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(args[1],"secured.png"));
        duration.SelectedIndex = 3;
        Dispatcher.UIThread.RunJobs();
        using var range = securedWindow.CaptureRenderedFrame()!;
        range.Save(Path.Combine(args[1],"range.png"));
    }
    securedWindow.Close();
    void Shot(Window view, string name)
    {
        Dispatcher.UIThread.RunJobs();
        if (args.Length < 2) return;
        using var prior = view.CaptureRenderedFrame()!;
        Dispatcher.UIThread.RunJobs();
        using var image = view.CaptureRenderedFrame()!;
        image.Save(Path.Combine(args[1],name + ".png"));
    }
    DesktopChecks.Run(dir, sourceDoc, pdf, prefs, Wait, Shot);
    Wait(UpdateChecks.Run(dir, Shot));

}
finally { Directory.Delete(dir,true); }
