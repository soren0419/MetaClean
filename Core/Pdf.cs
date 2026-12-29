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

    public static Properties Process(byte[] bytes, string? author, Stream? output, string? password = null)
    {
        if (bytes.AsSpan().IndexOf("%PDF-"u8) is < 0 or > 1024)
            throw new InvalidDataException("未识别出 PDF 文件。");
        bool checking = password != null && output == null;
        using var doc = checking
            ? PdfReader.Open(new MemoryStream(bytes), password, PdfDocumentOpenMode.Import)
            : PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Modify);
        bool encrypted = doc.SecuritySettings.IsEncrypted || bytes.AsSpan().IndexOf("/Encrypt "u8) >= 0;
        if (checking && !encrypted) throw new InvalidDataException("PDF 加密复核失败。");
        if (encrypted && !checking)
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
        if (output == null) return props;

        var xmp = author == null && xml != null
            ? Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting))
            : ChangeXmp(xml, author ?? info.Author);
        if (author != null)
        {
            info.Elements.Remove("/Author");
            info.Elements.Remove("/Keywords");
            if (author.Length != 0) info.Author = author;
        }
        catalog.Elements.Remove("/Metadata");
        doc.Options.ColorMode = PdfColorMode.Undefined;
        if (password != null)
        {
            doc.SecurityHandler.SetEncryptionToV5(encryptMetadata: true);
            doc.SecuritySettings.UserPassword = password;
            doc.SecuritySettings.OwnerPassword = password;
        }
        using var generated = new PreparedPdfStream(() =>
        {
            var entry = catalog.Elements.GetDictionary("/Metadata")?.Stream ??
                throw new InvalidDataException("无法保存 PDF 的 XMP 属性。");
            entry.Value = xmp;
        });
        doc.Save(generated, false);
        if (!generated.Prepared) throw new InvalidDataException("无法复核 PDF 元数据。");
        generated.WriteTo(output);
        return props;
    }

    // PDFsharp 6.2.4 regenerates XMP during PrepareForSave. Restore it when the
    // header is written, before PDFsharp serializes and encrypts any objects.
    sealed class PreparedPdfStream(Action prepare) : MemoryStream
    {
        internal bool Prepared { get; private set; }
        void Prepare()
        {
            if (Prepared) return;
            Prepared = true;
            prepare();
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            Prepare();
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Prepare();
            base.Write(buffer);
        }
        public override void WriteByte(byte value)
        {
            Prepare();
            base.WriteByte(value);
        }
    }
}
