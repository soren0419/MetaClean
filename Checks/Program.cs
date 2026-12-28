using System.IO.Compression;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Skia;
using Avalonia.Threading;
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
    var replaced = Documents.Write(extra, target, true);
    Assert(replaced.Path == extra.Path && replaced.Fields.Last == target &&
        Documents.Inspect(replaced.Backup!).Digest == extra.Digest, "missing properties + backup");
    Rejected(() => Documents.Write(extra, "", true), "changed original");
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
    Assert(!Directory.EnumerateFiles(dir, ".metaclean-*").Any(), "no temporary files");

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
    Wait(window.AddFiles(docs.Concat(docs)));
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
}
finally { Directory.Delete(dir,true); }
