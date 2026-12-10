using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Markup;

[assembly: AssemblyTitle("桌面侧栏")]
[assembly: AssemblyDescription("从屏幕右侧打开 Windows 桌面项目")]
[assembly: AssemblyProduct("桌面侧栏")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace DesktopShelf
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool first;
            using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DesktopShelf.Open"))
            using (var instance = new Mutex(true, @"Local\DesktopShelf.Instance", out first))
            {
                if (!first)
                {
                    signal.Set();
                    return;
                }

                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                using (Stream theme = Assembly.GetExecutingAssembly().GetManifestResourceStream("DesktopShelf.Theme.xaml"))
                    app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(theme));
                var sidebar = new Sidebar(Array.IndexOf(args, "--preview") < 0);
                sidebar.Show();
                if (Array.IndexOf(args, "--open") >= 0)
                    sidebar.SetExpanded(true);
                var wait = ThreadPool.RegisterWaitForSingleObject(signal,
                    (state, timedOut) => app.Dispatcher.BeginInvoke(new Action(() => sidebar.SetExpanded(true))),
                    null, Timeout.Infinite, false);
                try
                {
                    app.Run(sidebar);
                }
                finally
                {
                    wait.Unregister(null);
                }
            }
        }
    }
}
