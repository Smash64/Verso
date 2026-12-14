using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;

namespace Verso.App;

public partial class App : Application
{
    private Mutex? instance;
    private bool ownsInstance;
    private EventWaitHandle? activate;
    private RegisteredWaitHandle? activateWait;

    internal static string HomeDirectory => Path.GetFullPath(Environment.GetEnvironmentVariable("VERSO_DATA_DIRECTORY") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Verso"));

    internal static Verso.Core.WorkspaceLocation Location => new(HomeDirectory);
    internal static string DataDirectory => Location.Current;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(HomeDirectory.ToUpperInvariant())));
            var activationName = @"Local\Verso-Show-" + hash;
            activate = new EventWaitHandle(false, EventResetMode.AutoReset, activationName);
            instance = new Mutex(true, @"Local\Verso-" + hash, out ownsInstance);
            if (!ownsInstance)
            {
                activate.Set();
                Shutdown();
                return;
            }
            var warning = Location.ApplyPending();
            var temp = Path.Combine(DataDirectory, "Temp");
            Directory.CreateDirectory(temp);
            Environment.SetEnvironmentVariable("TEMP", temp);
            Environment.SetEnvironmentVariable("TMP", temp);
            var window = new MainWindow();
            MainWindow = window;
            window.EnableTray();
            window.Show();
            if (warning != null)
                VersoDialog.Show(window, "数据保存位置", new System.Windows.Controls.TextBlock
                { Text = warning, TextWrapping = TextWrapping.Wrap }, "关闭", canCancel: false);
            activateWait = ThreadPool.RegisterWaitForSingleObject(activate,
                (_, _) => Dispatcher.BeginInvoke(window.RestoreFromTray), null, Timeout.Infinite, false);
        }
        catch (Exception ex)
        {
            VersoDialog.Show(null, "无法打开本地工作区", new System.Windows.Controls.TextBlock
            { Text = ex.Message, TextWrapping = TextWrapping.Wrap }, "关闭", canCancel: false);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        activateWait?.Unregister(null);
        activate?.Dispose();
        if (ownsInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
