using Microsoft.Win32;
using System.IO;
using System.Text;
using System.Windows;

namespace SB2;

internal static class FileExport
{
    public static void Save(string filename, IEnumerable<string> lines)
    {
        var picker = new SaveFileDialog
        {
            FileName = filename,
            Filter = filename.EndsWith(".csv") ? "CSV 表格|*.csv" : "文本文件|*.txt",
            AddExtension = true
        };
        if (picker.ShowDialog() != true) return;
        try
        {
            File.WriteAllLines(picker.FileName, lines, new UTF8Encoding(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(ex.Message, "保存失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
