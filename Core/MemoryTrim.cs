using System.Runtime.InteropServices;

namespace NetSentry.Core;

/// <summary>
/// 把当前进程的物理内存工作集交还给系统（页面在下次需要时自动换回）。
/// 托盘程序大部分时间窗口是隐藏的，闲时修剪一下能明显降低任务管理器里看到的内存占用，
/// 不改变任何功能——被换出的页面在窗口重新打开时会自动加载回来。
/// </summary>
public static class MemoryTrim
{
    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    /// <param name="collect">先做一次垃圾回收，把已释放的堆真正还给系统再修剪。</param>
    public static void Trim(bool collect = true)
    {
        try
        {
            if (collect)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            EmptyWorkingSet(GetCurrentProcess());
        }
        catch { /* 修剪失败无所谓，纯属优化 */ }
    }
}
