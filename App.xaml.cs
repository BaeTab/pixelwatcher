using System.Windows.Threading;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace PixelWatch;

public partial class App : Application
{
    public App()
    {
        // 전역 예외 처리: UI 스레드에서 처리되지 않은 예외로 앱이 죽지 않도록.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"오류가 발생했습니다:\n{e.Exception.Message}", "PixelWatch",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            MessageBox.Show($"치명적 오류:\n{ex.Message}", "PixelWatch",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
