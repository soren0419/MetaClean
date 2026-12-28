using System.Text;
using System.Xml.Linq;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace MetaClean.Core;

internal static class Pdf
{
    static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    static readonly XNamespace Adobe = "http://ns.adobe.com/pdf/1.3/";
    static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    static readonly XName[] Authors = [Dc + "creator", Adobe + "Author"];
    static readonly XName[] Tags = [Dc + "subject", Adobe + "Keywords"];

    static string Values(XDocument? xml, XName[] fields)
    {
        if (xml == null) return "";
        var values = xml.Descendants().Where(e => fields.Contains(e.Name))
            .SelectMany(e => e.Descendants(Rdf + "li").Any()
                ? e.Descendants(Rdf + "li").Select(v => v.Value) : new[] { e.Value })
            .Concat(xml.Descendants().Attributes().Where(a => fields.Contains(a.Name)).Select(a => a.Value));
        return string.Join(" / ", values.Where(v => v.Length > 0).Distinct());
    }

    static byte[] ChangeXmp(XDocument? xmp, string author)
    {
        if (xmp == null)
        {
            XNamespace x = "adobe:ns:meta/";
            xmp = new XDocument(new XElement(x + "xmpmeta", new XAttribute(XNamespace.Xmlns + "x", x),
                new XElement(Rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", Rdf))));
        }
        var rdf = xmp.Descendants(Rdf + "RDF").FirstOrDefault() ??
            throw new InvalidDataException("无法识别 PDF 的 XMP 属性，已跳过。");
        var keys = Authors.Concat(Tags).ToArray();
        xmp.Descendants().Where(e => keys.Contains(e.Name)).Remove();
        xmp.Descendants().Attributes().Where(a => keys.Contains(a.Name)).Remove();
        if (author.Length != 0)
            rdf.Add(new XElement(Rdf + "Description", new XAttribute(Rdf + "about", ""),
                new XAttribute(XNamespace.Xmlns + "dc", Dc), new XElement(Dc + "creator",
                    new XElement(Rdf + "Seq", new XElement(Rdf + "li", author)))));
        if (!rdf.Elements().Any()) rdf.Add(new XElement(Rdf + "Description", new XAttribute(Rdf + "about", "")));
        return Encoding.UTF8.GetBytes(xmp.ToString(SaveOptions.DisableFormatting));
    }

    public static Properties Process(byte[] bytes, string? author, Stream? output)
    {
        if (bytes.AsSpan().IndexOf("%PDF-"u8) is < 0 or > 1024)
            throw new InvalidDataException("未识别出 PDF 文件。");
        using var doc = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Modify);
        if (doc.SecuritySettings.IsEncrypted || bytes.AsSpan().IndexOf("/Encrypt "u8) >= 0)
            throw new InvalidDataException("已跳过加密 PDF。");
        var catalog = doc.Internals.Catalog;
        if (catalog.Elements.ContainsKey("/Perms") || doc.Internals.GetAllObjects().OfType<PdfDictionary>()
            .Any(o => o.Elements.ContainsKey("/ByteRange") || o.Elements.GetName("/FT") == "/Sig"))
            throw new InvalidDataException("PDF 含签名或签名栏，已跳过。");
        if (doc.PageCount == 0) throw new InvalidDataException("PDF 没有页面。");
        XDocument? xml = null;
        if (catalog.Elements.ContainsKey("/Metadata"))
        {
            var block = catalog.Elements.GetDictionary("/Metadata")?.Stream;
            if (block == null || block.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("无法读取 PDF 属性。");
            xml = Documents.Xml(new MemoryStream(block.UnfilteredValue));
        }
        var info = doc.Info;
        var props = new Properties(info.Author, Keywords: info.Keywords.Length > 0 ? info.Keywords : Values(xml, Tags),
            Title: info.Title, Subject: info.Subject, XmpAuthor: Values(xml, Authors), Pages: doc.PageCount, HasXmp: xml != null);
        if (author == null || output == null) return props;

        var xmp = ChangeXmp(xml, author);
        info.Elements.Remove("/Author");
        info.Elements.Remove("/Keywords");
        if (author.Length != 0) info.Author = author;
        // Disconnect before PDFsharp compacts objects so no obsolete author packet is left in the file.
        catalog.Elements.Remove("/Metadata");
        using var generated = new MemoryStream();
        // Keep the original page transparency groups; the writer otherwise adds RGB groups.
        doc.Options.ColorMode = PdfColorMode.Undefined;
        doc.Save(generated, false);
        WriteWithXmp(generated.GetBuffer().AsSpan(0, (int)generated.Length), xmp, output);
        return props;
    }

    // PDFsharp 6.2.4 always regenerates the last object and would discard unrelated XMP fields.
    // Operate solely on our own writer's compact output, never on the input PDF's xref structure.
    // Replacing that last stream leaves every object offset unchanged. Only startxref moves.
    static void WriteWithXmp(ReadOnlySpan<byte> data, byte[] xmp, Stream dest)
    {
        static void Require(bool ok)
        {
            if (!ok) throw new InvalidDataException("无法安全写回 XMP，未保存。");
        }
        int marker = data.LastIndexOf("\nstartxref\n"u8) + 11;
        Require(marker > 10);
        int end = data[marker..].IndexOf((byte)'\n');
        Require(end > 0);
        int offset = int.Parse(data.Slice(marker, end));
        Require(offset < marker && data[offset..].StartsWith("xref\n0 "u8));
        var table = data[(offset + 7)..];
        int nl = table.IndexOf((byte)'\n');
        Require(nl > 0);
        int count = int.Parse(table[..nl]);
        Require(count > 1 && count <= table.Length / 20);
        var rows = table[(nl + 1)..];
        Require(rows[(count * 20)..].StartsWith("trailer"u8));
        int start = int.Parse(rows.Slice((count - 1) * 20, 10));
        var prefix = Encoding.ASCII.GetBytes($"{count - 1} 0 obj\n<</Type/Metadata/Subtype/XML/Length ");
        var original = data[start..offset];
        Require(original.StartsWith(prefix));
        int header = original.IndexOf(">>\nstream\n"u8);
        Require(header > prefix.Length);
        int length = int.Parse(original[prefix.Length..header]);
        ReadOnlySpan<byte> suffix = "\nendstream\nendobj\n"u8;
        Require(original[(header + 10 + length)..].SequenceEqual(suffix));
        dest.Write(data[..start]);
        dest.Write(prefix);
        dest.Write(Encoding.ASCII.GetBytes($"{xmp.Length}>>\nstream\n"));
        dest.Write(xmp);
        dest.Write(suffix);
        var newPosition = dest.Position;
        dest.Write(data[offset..marker]);
        dest.Write(Encoding.ASCII.GetBytes($"{newPosition}\n%%EOF\n"));
    }
}
