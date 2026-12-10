using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace DesktopShelf
{
    internal sealed class AppPicker : Window
    {
        private readonly TextBox query;
        private readonly ListBox list;
        private readonly TextBlock message;
        private readonly Button add;
        private List<DesktopItem> apps;
        private bool closed;

        public DesktopItem SelectedApp { get; private set; }

        public AppPicker(Window owner)
        {
            Title = "添加应用";
            Owner = owner;
            Width = 380;
            Height = 460;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            SetResourceReference(BackgroundProperty, "PickerFill");
            Grid root;
            using (Stream layout = Assembly.GetExecutingAssembly().GetManifestResourceStream("DesktopShelf.AppPicker.xaml"))
                root = (Grid)XamlReader.Load(layout);
            Content = root;
            query = (TextBox)root.FindName("Query");
            list = (ListBox)root.FindName("Apps");
            message = (TextBlock)root.FindName("Message");
            add = (Button)root.FindName("Add");
            add.Click += (sender, args) => AddSelection();
            list.SelectionChanged += (sender, args) => add.IsEnabled = list.SelectedItem != null;
            list.MouseDoubleClick += (sender, args) =>
            {
                if (ItemsControl.ContainerFromElement(list, args.OriginalSource as DependencyObject) != null)
                    AddSelection();
            };
            query.TextChanged += (sender, args) => Filter();
            Loaded += (sender, args) => { query.Focus(); LoadApps(); };
            Closed += (sender, args) => closed = true;
        }

        private void LoadApps()
        {
            var worker = new Thread(() =>
            {
                List<DesktopItem> result = null;
                try { result = ShellDesktop.ReadApps(); }
                catch (Exception) { }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (closed)
                        return;
                    apps = result;
                    if (apps == null)
                        message.Text = "无法读取应用列表，可从文件添加。";
                    else
                        Filter();
                }));
            }) { IsBackground = true, Name = "读取已安装应用" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }

        private void Filter()
        {
            if (apps == null)
                return;
            string text = query.Text.Trim();
            var matching = apps.Where(app => app.Name.IndexOf(text, StringComparison.CurrentCultureIgnoreCase) >= 0).ToList();
            list.ItemsSource = matching;
            list.SelectedIndex = matching.Count == 0 ? -1 : 0;
            message.Text = "未找到匹配的应用";
            message.Visibility = matching.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AddSelection()
        {
            var item = list.SelectedItem as DesktopItem;
            if (item == null)
                return;
            SelectedApp = item;
            DialogResult = true;
        }
    }
}
