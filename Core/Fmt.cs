namespace NetSentry.Core;

/// <summary>流量数值的人类可读格式化。</summary>
public static class Fmt
{
    public static string Bytes(double b)
    {
        if (b < 1024) return $"{b:0} B";
        b /= 1024;
        if (b < 1024) return $"{b:0.#} KB";
        b /= 1024;
        if (b < 1024) return $"{b:0.##} MB";
        b /= 1024;
        return $"{b:0.##} GB";
    }

    public static string Rate(double bytesPerSec) => Bytes(bytesPerSec) + "/s";
}
