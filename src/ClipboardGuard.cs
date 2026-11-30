using System.Drawing;

namespace SnipasteOcr;

/// <summary>
/// 剪贴板写入助手: Win32 剪贴板是独占打开的, 输入法 / 远控 / 索引服务常常占着不放,
/// OpenClipboard 会直接失败, 因此这里做几次短退避重试; 全部失败返回 false 让调用方给出提示
/// </summary>
internal static class ClipboardGuard
{
    private const int RetryCount = 4;
    private const int RetryDelayMs = 40;

    /// <summary>写入纯文本; 失败返回 false</summary>
    public static bool TrySetText(string text) => Try(() => Clipboard.SetText(text));

    /// <summary>写入图片 (WinForms 会复制一份数据, 调用方随后释放原图是安全的); 失败返回 false</summary>
    public static bool TrySetImage(Image image) => Try(() => Clipboard.SetImage(image));

    private static bool Try(Action action)
    {
        for (int i = 0; i < RetryCount; i++)
        {
            try
            {
                action();
                return true;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                // CLIPBRD_E_CANT_OPEN: 别的进程正占着剪贴板, 短等后重试
                if (i == RetryCount - 1)
                    return false;
                Thread.Sleep(RetryDelayMs);
            }
            catch (InvalidOperationException)
            {
                // 当前会话拿不到剪贴板, 重试也没有意义
                return false;
            }
        }
        return false;
    }
}
