using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace MetaClean.Core;

public sealed record Properties(string Author, string Last = "", string Company = "", string Manager = "",
    string Notes = "", string Keywords = "", string Title = "", string Subject = "", string XmpAuthor = "",
    int Pages = 0, bool HasXmp = false, int? EditMinutes = null)
{
    public bool Pdf => Pages > 0;
    public string VisibleAuthor => Author.Length == 0 ? XmpAuthor : Author;
    public void Verify(Properties before, string? target, int? minutes)
    {
        bool invalid = target == null
            ? Author != before.Author || Last != before.Last || Company != before.Company ||
              Manager != before.Manager || Notes != before.Notes || Keywords != before.Keywords ||
              (before.HasXmp && XmpAuthor != before.XmpAuthor)
            : Author != target || Last != (Pdf ? "" : target) || Company != "" || Manager != "" ||
              Notes != "" || Keywords != "" || (HasXmp && XmpAuthor != target);
        if (invalid || before.Pages != Pages || before.Title != Title || before.Subject != Subject ||
            (before.HasXmp && !HasXmp) || EditMinutes != minutes)
            throw new InvalidDataException("复核时发现文档属性或页数不符，未保存。");
    }
}

public record Preview(string Path, string Digest, Properties Fields);
public enum SaveMode { Copy, WithBackup, Direct }
public record Result(string Path, string? Backup, Properties Fields, bool Encrypted = false, bool Hidden = false,
    SaveMode Mode = SaveMode.Copy, Preview? Updated = null);

public sealed class DocumentBusyException(bool replacing, IOException cause) : IOException(
    replacing ? "原件被占用，无法覆盖。请先关闭文档，或改为另存副本。"
              : "文件正在被占用。请保存并关闭文档后点「重试」。", cause);

public sealed class DocumentChangedException() : IOException("文件已更新。请点「重试」核对最新属性后再处理。");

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

    const FileShare SharedRead = FileShare.ReadWrite | FileShare.Delete;
    const int MaxBytes = 128 * 1024 * 1024;

    // Some editors hold write access but allow other processes to read. An open
    // with FileShare.Read alone would deny the editor's existing write access.
    public static bool IsBusy(IOException ex) => ex is DocumentBusyException ||
        (ex.HResult & 0xffff) is 32 or 33 ||
        (!OperatingSystem.IsWindows() && ex.HResult is 11 or 35);

    static FileStream OpenSource(string path, FileShare share)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) && new FileInfo(path).LinkTarget != null)
            throw new InvalidDataException("请直接选择原始文件。");
        return File.Open(path, FileMode.Open, FileAccess.Read, share);
    }

    static (byte[] Data, string Hash) Read(string path, bool replace = false)
    {
        if (!Supports(path)) throw new InvalidDataException("仅支持 DOCX、XLSX、PPTX 和 PDF。");
        if (Path.GetFileName(path).StartsWith("~$")) throw new InvalidDataException("跳过 Office 临时文件。");
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                byte[] bytes;
                using (var input = OpenSource(path, replace ? FileShare.None : SharedRead))
                {
                    var length = input.Length;
                    if (length is <= 0 or > MaxBytes) throw new InvalidDataException("文件为空或超过 128 MB。");
                    bytes = new byte[length];
                    input.ReadExactly(bytes);
                    if (input.Length != length) throw new DocumentChangedException();
                }
                var hash = Digest(bytes);
                // Reopen by name to catch saves that replace the file while it is being read.
                if (!replace) Unchanged(path, hash, SharedRead);
                return (bytes, hash);
            }
            catch (IOException ex) when (IsBusy(ex) || ex is EndOfStreamException or DocumentChangedException)
            {
                if (attempt >= 3)
                {
                    if (IsBusy(ex)) throw new DocumentBusyException(replace, ex);
                    throw new DocumentChangedException();
                }
                Thread.Sleep(70 << attempt);
            }
        }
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
        var (data, hash) = Read(path);
        return new(path, hash, Transform(path, data, null, null));
    }

    static void Unchanged(string path, string digest, FileShare share)
    {
        using var source = OpenSource(path, share);
        if (source.Length is <= 0 or > MaxBytes || Convert.ToHexString(SHA256.HashData(source)) != digest)
            throw new DocumentChangedException();
    }

    static void CheckWritable(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
            throw new InvalidDataException("原件为只读文件，无法修改。请取消只读或改为另存副本。");
    }

    public static Result Write(Preview input, string? author = "", SaveMode mode = SaveMode.Copy,
        EditTime? editing = null, string? password = null, bool hide = false)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        bool replace = mode != SaveMode.Copy;
        author = author?.Trim();
        if (author != null)
        {
            if (author.Length > 120 || author.Any(char.IsControl))
                throw new ArgumentException("作者不能包含控制字符或超过 120 个字符。");
            XmlConvert.VerifyXmlChars(author);
        }
        if (password != null && FileOptionsPolicy.PasswordError(password) is string error)
            throw new ArgumentException(error);
        if (mode == SaveMode.WithBackup && (password != null || hide))
            throw new ArgumentException("加密或隐藏时请选择另存副本或直接修改原件。");
        if (hide && !FileOptionsPolicy.CanHide) throw new PlatformNotSupportedException();
        bool changeTime = !input.Fields.Pdf && editing != null;
        var minutes = changeTime ? editing!.Select() : input.Fields.EditMinutes;
        if (author == null && !changeTime && password == null && !hide)
            throw new InvalidDataException("未选择适合该文件的处理方式。");
        if (replace) CheckWritable(input.Path);
        var (data, hash) = Read(input.Path, replace);
        if (hash != input.Digest) throw new DocumentChangedException();
        if (mode == SaveMode.Direct && hide && author == null && !changeTime && password == null)
        {
            Unchanged(input.Path, input.Digest, FileShare.None);
            FileOptionsPolicy.SetHidden(input.Path, true);
            return new(input.Path, null, input.Fields, Hidden: true, Mode: mode, Updated: input);
        }
        var dir = Path.GetDirectoryName(input.Path)!;
        var stem = Path.GetFileNameWithoutExtension(input.Path);
        var ext = Path.GetExtension(input.Path);
        // Work in the original directory so the final rename stays on one volume.
        var temp = Path.Combine(dir, $"metaclean-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Properties after;
            Preview? updated = null;
            using (var stream = new FileStream(temp, options))
            {
                created = true;
                if (input.Fields.Pdf)
                {
                    if (author == null && password == null) stream.Write(data);
                    else Pdf.Process(data, author, stream, password);
                    stream.Flush(true);
                    if (stream.Length > MaxBytes * 2L) throw new InvalidDataException("输出文件过大。");
                    stream.Position = 0;
                    var bytes = new byte[stream.Length];
                    stream.ReadExactly(bytes);
                    after = Pdf.Process(bytes, null, null, password);
                }
                else
                {
                    byte[] package = data;
                    if (author != null || changeTime)
                    {
                        using var processed = new MemoryStream();
                        Office.Process(ext, data, author, processed, changeTime, minutes);
                        if (processed.Length > MaxBytes * 2L) throw new InvalidDataException("输出文件过大。");
                        package = processed.ToArray();
                    }
                    if (password != null)
                    {
                        var writer = new ExcelEncryptor.Encrypt(ExcelEncryptor.AesKeySize.Aes256,
                            ExcelEncryptor.HashAlgorithmType.Sha512);
                        writer.EncryptToStream(package, stream, password);
                        stream.Flush(true);
                        var check = ExcelEncryptor.Encrypt.VerifyOutput(stream, password);
                        if (!check.AsSpan().SequenceEqual(package))
                            throw new InvalidDataException("加密文件复核失败，未保存。");
                        after = Office.Process(ext, check, null, null);
                    }
                    else
                    {
                        stream.Write(package);
                        stream.Flush(true);
                        stream.Position = 0;
                        stream.ReadExactly(package);
                        after = Office.Process(ext, package, null, null);
                    }
                }
                after.Verify(input.Fields, author, minutes);
                if (replace && password == null)
                {
                    stream.Position = 0;
                    updated = new(input.Path, Convert.ToHexString(SHA256.HashData(stream)), after);
                }
            }
            if (replace)
            {
                string? backup = mode == SaveMode.WithBackup ? Path.Combine(dir, $"{stem}_原件备份_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}{ext}") : null;
                try
                {
                    if (hide || (FileOptionsPolicy.CanHide && FileOptionsPolicy.IsHidden(input.Path)))
                        FileOptionsPolicy.SetHidden(temp, true);
                    CheckWritable(input.Path);
                    Unchanged(input.Path, input.Digest, FileShare.None);
                    // A null backup is intentional in Direct mode. Never pre-delete the input.
                    File.Replace(temp, input.Path, backup);
                    created = false;
                }
                catch (IOException ex) when (IsBusy(ex)) { throw new DocumentBusyException(true, ex); }
                return new(input.Path, backup, after, password != null, hide, mode, updated);
            }
            Unchanged(input.Path, input.Digest, SharedRead);
            if (hide) FileOptionsPolicy.SetHidden(temp, true);
            string label = password == null ? "_净签" : "_净签_已加密";
            for (var i = 1; i <= 999; i++)
            {
                string suffix = i == 1 ? "" : $" ({i})";
                var dest = Path.Combine(dir, $"{stem}{label}{suffix}{ext}");
                try { File.Move(temp, dest, false); created = false; return new(dest, null, after, password != null, hide); }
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
