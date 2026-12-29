using System.IO.Compression;
using System.Xml.Linq;

namespace MetaClean.Core;

internal static class Office
{
    const string Relations = "_rels/.rels", Types = "[Content_Types].xml";
    const string CoreNs = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    const string Dc = "http://purl.org/dc/elements/1.1/";
    const string CoreRel = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";
    const string CoreType = "application/vnd.openxmlformats-package.core-properties+xml";
    const string AppNs = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
    const string AppRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties";
    const string AppType = "application/vnd.openxmlformats-officedocument.extended-properties+xml";
    static readonly string[] Personal = ["creator", "lastModifiedBy", "description", "keywords"];
    static readonly string[] Extended = ["Company", "Manager"];

    static string Field(XDocument? x, string name) =>
        string.Join(" / ", x?.Root?.Elements().Where(e => e.Name.LocalName == name).Select(e => e.Value) ?? []);

    public static Properties Process(string ext, byte[] data, string? author, Stream? destination,
        bool changeTime = false, int? minutes = null)
    {
        if (!data.AsSpan().StartsWith("PK"u8))
            throw new InvalidDataException("文件已加密或不是标准 Office 文档。");
        using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
        if (zip.Entries.Count > 30000 || zip.Entries.Sum(e => e.Length) > 768L * 1024 * 1024)
            throw new InvalidDataException("解压后内容过大，已跳过。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in zip.Entries)
        {
            if (!names.Add(e.FullName) || e.FullName.Contains('\\') || e.FullName.Split('/').Contains(".."))
                throw new InvalidDataException("压缩包目录异常。");
            if (e.FullName.StartsWith("_xmlsignatures/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("检测到数字签名，已跳过。");
        }
        string main = ext switch { ".docx" => "word/document.xml", ".xlsx" => "xl/workbook.xml", _ => "ppt/presentation.xml" };
        if (zip.GetEntry(main) == null) throw new InvalidDataException("文档格式与扩展名不符。");
        XDocument Load(string path)
        {
            var e = zip.GetEntry(path) ?? throw new InvalidDataException("未找到文档属性索引。");
            if (e.Length > 8 * 1024 * 1024) throw new InvalidDataException("文档属性异常大。");
            using var s = e.Open();
            return Documents.Xml(s);
        }
        var rels = Load(Relations);
        var types = Load(Types);
        var links = rels.Root!.Elements().ToList();
        if (links.Any(e => ((string?)e.Attribute("Type"))?.Contains("digital-signature", StringComparison.OrdinalIgnoreCase) == true))
            throw new InvalidDataException("检测到数字签名，已跳过。");
        string Locate(string kind, string fallback)
        {
            var matches = links.Where(e => ((string?)e.Attribute("Type"))?.EndsWith("/" + kind) == true).ToArray();
            if (matches.Length == 0)
            {
                if (names.Contains(fallback)) throw new InvalidDataException("属性文件缺少关联，已跳过。");
                return fallback;
            }
            if (matches.Length != 1) throw new InvalidDataException("属性文件关联重复。");
            string path = Uri.UnescapeDataString(((string?)matches[0].Attribute("Target") ?? "").TrimStart('/'));
            if (zip.GetEntry(path) == null || path == main || (path != fallback && names.Contains(fallback)))
                throw new InvalidDataException("无法安全定位属性文件。");
            return path;
        }
        string corePath = Locate("core-properties", "docProps/core.xml");
        string appPath = Locate("extended-properties", "docProps/app.xml");
        var core = zip.GetEntry(corePath) == null ? null : Load(corePath);
        var app = zip.GetEntry(appPath) == null ? null : Load(appPath);
        if ((core != null && core.Root?.Name.LocalName != "coreProperties") ||
            (app != null && app.Root?.Name.LocalName != "Properties"))
            throw new InvalidDataException("文档属性结构异常。");
        int? currentTime = int.TryParse(Field(app, "TotalTime"), out int t) && t >= 0 ? t : null;
        var before = new Properties(Field(core, "creator"), Field(core, "lastModifiedBy"), Field(app, "Company"),
            Field(app, "Manager"), Field(core, "description"), Field(core, "keywords"), Field(core, "title"), Field(core, "subject"), EditMinutes: currentTime);
        if (destination == null) return before;
        var edits = new Dictionary<string, XDocument>();
        void Link(string path, string relationship, string contentType)
        {
            string id = "rIdMetaClean";
            while (rels.Root!.Elements().Any(x => (string?)x.Attribute("Id") == id)) id += "1";
            rels.Root.Add(new XElement(rels.Root.Name.Namespace + "Relationship", new XAttribute("Id", id),
                new XAttribute("Type", relationship), new XAttribute("Target", path)));
            if (!types.Root!.Elements().Any(x => (string?)x.Attribute("PartName") == "/" + path))
                types.Root.Add(new XElement(types.Root.Name.Namespace + "Override",
                    new XAttribute("PartName", "/" + path), new XAttribute("ContentType", contentType)));
            edits[Relations] = rels;
            edits[Types] = types;
        }
        if (core == null && author != null && (author.Length != 0 || ext == ".xlsx"))
        {
            core = new XDocument(new XElement(XName.Get("coreProperties", CoreNs),
                new XAttribute(XNamespace.Xmlns + "cp", CoreNs), new XAttribute(XNamespace.Xmlns + "dc", Dc)));
            Link(corePath, CoreRel, CoreType);
        }
        if (app == null && changeTime && minutes.HasValue)
        {
            app = new XDocument(new XElement(XName.Get("Properties", AppNs)));
            Link(appPath, AppRel, AppType);
        }
        if (core != null && author != null)
        {
            core.Root!.Elements().Where(e => Personal.Contains(e.Name.LocalName)).Remove();
            // A missing creator triggers a default author in some spreadsheet readers.
            XNamespace dc = core.Root.GetNamespaceOfPrefix("dc") ?? Dc;
            var creator = new XElement(XName.Get("creator", Dc), author);
            if (dc.NamespaceName != Dc || core.Root.GetNamespaceOfPrefix("dc") == null)
                creator.Add(new XAttribute(XNamespace.Xmlns + "dc", Dc));
            core.Root.Add(creator, new XElement(core.Root.Name.Namespace + "lastModifiedBy", author));
            edits[corePath] = core;
        }
        if (app != null)
        {
            if (author != null)
                app.Root!.Elements().Where(e => Extended.Contains(e.Name.LocalName)).Remove();
            if (changeTime)
            {
                app.Root!.Elements().Where(e => e.Name.LocalName == "TotalTime").Remove();
                if (minutes.HasValue)
                    app.Root.Add(new XElement(app.Root.Name.Namespace + "TotalTime", minutes.Value));
            }
            edits[appPath] = app;
        }

        // No extraction to disk and no Office automation. Keep every unedited part byte for byte after inflation.
        using var result = new ZipArchive(destination, ZipArchiveMode.Create, true);
        foreach (var entry in zip.Entries)
        {
            var copy = result.CreateEntry(entry.FullName, CompressionLevel.Fastest);
            copy.LastWriteTime = entry.LastWriteTime;
            copy.ExternalAttributes = entry.ExternalAttributes;
            using var output = copy.Open();
            if (edits.Remove(entry.FullName, out var changed)) changed.Save(output, SaveOptions.DisableFormatting);
            else
            {
                using var src = entry.Open();
                src.CopyTo(output);
                if (output.Position != entry.Length) throw new InvalidDataException("压缩包条目长度异常。");
            }
        }
        foreach (var (name, x) in edits)
        {
            using var output = result.CreateEntry(name).Open();
            x.Save(output, SaveOptions.DisableFormatting);
        }
        return before;
    }
}
