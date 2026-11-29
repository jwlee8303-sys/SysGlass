using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using SysGlass.Services.WindowFlash;
using SysGlass.Utilities;
using SysGlass.ViewModels;

namespace SysGlass.Views;

/// <summary>창 깜빡임 감시 창. 창을 닫아도 감시 ON/OFF 상태는 유지되며(트레이에서 다시 열 수 있음), 앱 종료 시 모두 정리된다.</summary>
public partial class WindowFlashWindow : Window
{
    private readonly WindowFlashViewModel _vm;

    public WindowFlashWindow(WindowFlashViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        SourceInitialized += (_, _) => WindowStyleHelper.UseDarkTitleBar(new WindowInteropHelper(this).Handle);
        Closed += (_, _) => _vm.Dispose();
    }

    private void OnClear(object sender, RoutedEventArgs e) => _vm.Clear();

    private void OnExport(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "CSV 내보내기",
            Filter = "CSV 파일 (*.csv)|*.csv",
            FileName = $"flash-export-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            int n = _vm.Export(dlg.FileName);
            MessageBox.Show(this, $"{n:#,0}건을 저장했습니다.\n{dlg.FileName}", "CSV 내보내기", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Logger.Error("창 깜빡임 CSV 내보내기 실패", ex);
            MessageBox.Show(this, "저장하지 못했습니다.\n\n" + ex.Message, "CSV 내보내기", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_vm.LogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { _vm.LogDirectory }, UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) { Logger.Error("창 깜빡임 기록 폴더 열기 실패", ex); }
    }

    private void OnCopyCommandLine(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is WindowFlashItem item) TrySetClipboard(item.CommandLine);
    }

    private void OnCopyRelated(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is WindowFlashItem { RelatedToolTip: { } text }) TrySetClipboard(text);
    }

    private void OnCopyRow(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is WindowFlashItem item)
            TrySetClipboard(WindowFlashMonitor.CsvHeaderLine + Environment.NewLine + WindowFlashMonitor.ToCsvLine(item.Entry));
    }

    private static void TrySetClipboard(string text)
    {
        try { Clipboard.SetText(text); }
        catch (Exception ex) { Logger.Error("클립보드 복사 실패", ex); }
    }
}
