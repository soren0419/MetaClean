using System.IO.Compression;
using System.Xml.Linq;
using MetaClean.Core;
using PdfSharp.Pdf.IO;
using System.Text;

internal static class ProtectionChecks
{
    public const string ExamplePassword = "Sample.安全72";
    public static void Check(string dir, string[] office, string pdf)
    {
        static void Require(bool ok, string label)
        {
            if (!ok) throw new Exception(label);
            Console.WriteLine("PASS " + label);
        }
        foreach (string f in office)
        {
            string ext = Path.GetExtension(f);
            var source = Documents.Inspect(f);
            var set = Documents.Write(source, null, editing: new(158,158));
            var random = Documents.Write(source, "作者", editing: new(120,480));
            var clear = Documents.Write(Documents.Inspect(set.Path), null, editing: EditTime.Clear);
            Require(set.Fields.EditMinutes == 158 && set.Fields.Author == source.Fields.Author &&
                set.Fields.Company == source.Fields.Company && random.Fields.EditMinutes is >=120 and <=480 &&
                random.Fields.Author == "作者" && clear.Fields.EditMinutes == null, "time field modes " + ext);
            var secured = Documents.Write(source, null, password: ExamplePassword);
            var securedAgain = Documents.Write(source, "新作者", editing: new(200,250), password: ExamplePassword);
            bool refused = false;
            try { Documents.Inspect(secured.Path); } catch (InvalidDataException) { refused = true; }
            Require(refused && secured.Encrypted && secured.Fields == source.Fields &&
                securedAgain.Fields.EditMinutes is >=200 and <=250 && securedAgain.Fields.Author == "新作者" &&
                Documents.Inspect(f) == source && File.ReadAllBytes(secured.Path).AsSpan().StartsWith(
                new byte[]{0xd0,0xcf,0x11,0xe0}), "native opening password + metadata " + ext);
        }
        string noprops = Path.Combine(dir, "新文档.docx");
        using (var zip = ZipFile.Open(noprops, ZipArchiveMode.Create))
        {
            foreach (var (name, content) in new[] {("word/document.xml","<document/>"),("_rels/.rels","<Relationships/>"),("[Content_Types].xml","<Types/>")})
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(content);
            }
        }
        var created = Documents.Write(Documents.Inspect(noprops), "记录", editing:new(300,300));
        using (var zip = ZipFile.OpenRead(created.Path))
        {
            using var rel = zip.GetEntry("_rels/.rels")!.Open();
            var ids = XDocument.Load(rel).Root!.Elements().Select(e=>(string?)e.Attribute("Id")).ToArray();
            Require(created.Fields.EditMinutes == 300 && ids.Length == 2 && ids.Distinct().Count() == 2,
                "create missing app and core properties with distinct relationships");
        }
        var input = Documents.Inspect(pdf);
        var pdfResult = Documents.Write(input, "清风 & <Sky>", editing:new(150,250), password:ExamplePassword);
        using (var read = PdfReader.Open(pdfResult.Path, ExamplePassword, PdfDocumentOpenMode.Import))
            Require(read.Info.Author == "清风 & <Sky>" && read.PageCount == input.Fields.Pages &&
                pdfResult.Fields.EditMinutes == null, "PDF encrypted metadata and page count");
        foreach (string? key in new string?[]{null, "example-bad"})
        {
            bool blocked = false;
            try { using var doc = key == null ? PdfReader.Open(pdfResult.Path,PdfDocumentOpenMode.Import) : PdfReader.Open(pdfResult.Path,key,PdfDocumentOpenMode.Import); }
            catch (PdfReaderException) { blocked = true; }
            Require(blocked, key == null ? "PDF refuses missing password" : "PDF refuses wrong password");
        }
        foreach(string invalid in new[]{""," "," spaces",new string('界',43)})
            if (FileOptionsPolicy.PasswordError(invalid) == null) throw new Exception("password validation");
        Require(FileOptionsPolicy.PasswordError(ExamplePassword) == null, "password validation");
        bool stopped = false;
        try { Documents.Write(input, null, mode:SaveMode.WithBackup,password:ExamplePassword); }
        catch (ArgumentException) { stopped = true; }
        Require(stopped && Documents.Inspect(pdf) == input,"refuse plaintext backup when encrypting");
        if (FileOptionsPolicy.CanHide)
        {
            var file = Documents.Write(input,null,hide:true);
            bool hidden = FileOptionsPolicy.IsHidden(file.Path);
            FileOptionsPolicy.SetHidden(file.Path,false);
            Require(hidden && !FileOptionsPolicy.IsHidden(file.Path) && !FileOptionsPolicy.IsHidden(pdf),"hide and reveal output only");
        }
    }
}
