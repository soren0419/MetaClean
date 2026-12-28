using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace MetaClean.Core;

public sealed record Properties(string Author, string Last = "", string Company = "", string Manager = "",
    string Notes = "", string Keywords = "", string Title = "", string Subject = "", string XmpAuthor = "",
    int Pages = 0, bool HasXmp = false)
{
    public bool Pdf => Pages > 0;
    public string VisibleAuthor => Author.Length == 0 ? XmpAuthor : Author;
    public void Verify(Properties before, string target)
    {
        if (Author != target || Last != (Pdf ? "" : target) || Company != "" || Manager != "" ||
            Notes != "" || Keywords != "" || (HasXmp && XmpAuthor != target) ||
            before.Pages != Pages || before.Title != Title || before.Subject != Subject ||
            (before.HasXmp && !HasXmp))
            throw new InvalidDataException("复核时发现文档属性或页数不符，未保存。");
    }
}

public record Preview(string Path, string Digest, Properties Fields);
public record Result(string Path, string? Backup, Properties Fields);

public static class Documents
{
    public static readonly string[] Extensions = [".docx", ".xlsx", ".pptx", ".pdf"];
    public static bool Supports(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    internal static XDocument Xml(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = 8 * 1024 * 1024
        });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    static byte[] Read(string path)
    {
        if (!Supports(path)) throw new InvalidDataException("仅支持 DOCX、XLSX、PPTX 和 PDF。");
        if (Path.GetFileName(path).StartsWith("~$")) throw new InvalidDataException("跳过 Office 临时文件。");
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) && new FileInfo(path).LinkTarget != null)
            throw new InvalidDataException("请直接选择原始文件。");
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 128 * 1024 * 1024) throw new InvalidDataException("文件为空或超过 128 MB。");
        var data = new byte[input.Length];
        input.ReadExactly(data);
        return data;
    }

    static Properties Transform(string path, byte[] bytes, string? target, Stream? output)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext == ".pdf" ? Pdf.Process(bytes, target, output) : Office.Process(ext, bytes, target, output);
    }

    static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    public static Preview Inspect(string file)
    {
        var path = Path.GetFullPath(file);
        var data = Read(path);
        return new(path, Digest(data), Transform(path, data, null, null));
    }

    static void Unchanged(string path, string digest)
    {
        using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (Convert.ToHexString(SHA256.HashData(source)) != digest)
            throw new IOException("原件已更改，请移除后重新添加。");
    }

    // Work in the original directory so the final rename stays on one volume.
    public static Result Write(Preview input, string author = "", bool replace = false)
    {
        author = author.Trim();
        if (author.Length > 120 || author.Any(char.IsControl))
            throw new ArgumentException("作者不能包含控制字符或超过 120 个字符。");
        XmlConvert.VerifyXmlChars(author);
        var data = Read(input.Path);
        if (Digest(data) != input.Digest) throw new IOException("原件已更改，请移除后重新添加。");
        var dir = Path.GetDirectoryName(input.Path)!;
        var stem = Path.GetFileNameWithoutExtension(input.Path);
        var ext = Path.GetExtension(input.Path);
        var temp = Path.Combine(dir, $".metaclean-{Guid.NewGuid():N}{ext}");
        var created = false;
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            {
                created = true;
                Transform(input.Path, data, author, stream);
                stream.Flush(true);
            }
            var after = Inspect(temp).Fields;
            after.Verify(input.Fields, author);
            if (replace)
            {
                var backup = Path.Combine(dir, $"{stem}_原件备份_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}{ext}");
                Unchanged(input.Path, input.Digest);
                File.Replace(temp, input.Path, backup);
                return new(input.Path, backup, after);
            }
            for (var i = 1; i <= 999; i++)
            {
                string suffix = i == 1 ? "" : $" ({i})";
                var dest = Path.Combine(dir, $"{stem}_净签{suffix}{ext}");
                try { File.Move(temp, dest, false); return new(dest, null, after); }
                catch (IOException) when (File.Exists(dest)) { }
            }
            throw new IOException("同名副本过多，请先整理文件夹。");
        }
        finally
        {
            if (created && File.Exists(temp)) File.Delete(temp);
        }
    }
}
