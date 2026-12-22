using System.Windows;

namespace SB2;

public partial class App : Application { }

internal static class Launcher
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [UpdateService.ApplySwitch or UpdateService.AdminSwitch, ..])
        {
            try { return UpdateService.ApplyUpdate(args); }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message + "\n请关闭其他工作台窗口后重试，或从 GitCode 下载单文件版。",
                    "SB2 更新未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
                return 1;
            }
        }

        if (args is ["--restart-failed"])
        {
            MessageBox.Show("无法自动启动，请手动打开原目录中的工作台。", "SB2 更新提示");
            return 1;
        }

        App.Main();
        return 0;
    }
}
