using System.Text;

namespace MetaClean.Core;

// No selection means keep the original field. A range is sampled once per file.
public sealed record EditTime(int Minimum, int Maximum)
{
    public static readonly EditTime Clear = new(-1, -1);
    public const int Limit = 5256000;
    internal int? Select()
    {
        if (this == Clear) return null;
        if (Minimum < 0 || Maximum < Minimum || Maximum > Limit)
            throw new ArgumentException("请检查时长范围。上限不能小于下限。");
        return Random.Shared.Next(Minimum, Maximum + 1);
    }

    public static string Display(int? minutes) => minutes switch {
        null => "未记录",
        < 60 => $"{minutes} 分钟",
        _ => $"{minutes / 60} 小时 {minutes % 60} 分钟"
    };
}

public static class FileOptionsPolicy
{
    public static bool CanHide => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    public static string? PasswordError(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "请填写打开密码。";
        if (value.Any(char.IsControl)) return "密码不能包含换行或控制字符。";
        if (value.Length > 127 || Encoding.UTF8.GetByteCount(value) > 127)
            return "密码过长，最多 127 个 UTF-8 字节。";
        if (value != value.Trim()) return "请移除密码开头或结尾的空格。";
        // Avoid readers silently applying compatibility normalization.
        if (!value.IsNormalized(NormalizationForm.FormKC))
            return "请使用普通字符，避免不同阅读器对特殊符号处理不一致。";
        return null;
    }

    public static bool IsHidden(string path) => File.GetAttributes(path).HasFlag(FileAttributes.Hidden);
    public static void SetHidden(string path, bool hide)
    {
        if (!CanHide) throw new PlatformNotSupportedException();
        var current = File.GetAttributes(path);
        if ((current & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("请选择普通本地文档。");
        var next = hide ? current | FileAttributes.Hidden : current & ~FileAttributes.Hidden;
        if (next != current) File.SetAttributes(path, next == 0 ? FileAttributes.Normal : next);
        if (IsHidden(path) != hide)
            throw new InvalidDataException("此位置不支持更改隐藏属性。");
    }
}
