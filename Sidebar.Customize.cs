using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace DesktopShelf
{
    internal sealed partial class Sidebar
    {
        private ShelfLayout shelfLayout = new ShelfLayout();
        private List<DesktopItem> desktopItems = new List<DesktopItem>();
        private ContextMenu[] openMenus;
        private MenuItem restoreMenu;
        private bool layoutUnavailable, choosingItem, draggingItem;
        private DesktopItem dragItem;
        private Point dragStart;
        private DropLine dropLine;
        private AdornerLayer dropLayer;
        private ScrollViewer listScroller;
        private long lastDragScroll;

        private void ConfigureCustomization(ContextMenu settingsMenu)
        {
            try { shelfLayout = ShelfLayout.Load(); }
            catch (Exception ex)
            {
                layoutUnavailable = true;
                actionError = "无法读取已保存的侧栏布局：" + ex.Message;
            }

            restoreMenu = new MenuItem { Header = "恢复移除的桌面项目" };
            settingsMenu.Items.Insert(0, restoreMenu);

            var addButton = Find<Button>("AddItem");
            var addMenu = new ContextMenu { PlacementTarget = addButton, Placement = PlacementMode.Bottom };
            var installed = new MenuItem { Header = "从已安装应用添加…" };
            installed.Click += (sender, args) => PickInstalledApp();
            var files = new MenuItem { Header = "选择程序、文件或快捷方式…" };
            files.Click += (sender, args) => PickFiles();
            addMenu.Items.Add(installed);
            addMenu.Items.Add(files);
            addButton.ContextMenu = addMenu;
            addButton.Click += (sender, args) => addMenu.IsOpen = true;

            var itemMenu = new ContextMenu();
            var remove = new MenuItem { Header = "从侧栏移除" };
            remove.Click += (sender, args) => RemoveItem(items.SelectedItem as DesktopItem);
            itemMenu.Items.Add(remove);
            items.ContextMenu = itemMenu;
            items.ContextMenuOpening += (sender, args) => args.Handled = items.SelectedItem == null;
            items.PreviewMouseRightButtonDown += (sender, args) =>
            {
                var row = ItemRow(args.OriginalSource);
                items.SelectedItem = row == null ? null : row.Content;
            };
            openMenus = new[] { settingsMenu, addMenu, itemMenu };

            items.PreviewMouseLeftButtonDown += (sender, args) =>
            {
                var row = ItemRow(args.OriginalSource);
                dragItem = row == null ? null : row.Content as DesktopItem;
                dragStart = args.GetPosition(items);
            };
            items.PreviewMouseMove += StartDrag;
            items.PreviewMouseLeftButtonUp += (sender, args) => dragItem = null;
            panel.AllowDrop = true;
            panel.PreviewDragOver += TrackDrop;
            panel.PreviewDragLeave += (sender, args) => ClearDropLine();
            panel.PreviewDrop += DropItems;
            handle.AllowDrop = true;
            handle.DragOver += (sender, args) =>
            {
                if (args.Data.GetDataPresent(DataFormats.FileDrop) && !expanded)
                    SetExpanded(true, focusSearch: false);
            };
        }

        private void RebuildItems()
        {
            var next = shelfLayout.Arrange(desktopItems);
            bool same = next.Count == allItems.Count && next.Zip(allItems, SameItem).All(equal => equal);
            if (same)
                UpdateStatus();
            else
            {
                allItems = next;
                ApplySearch();
            }
        }

        private static bool SameItem(DesktopItem left, DesktopItem right)
        {
            return ShelfLayout.PathComparer.Equals(left.Path, right.Path) && left.Name == right.Name
                && (ReferenceEquals(left.Id, right.Id)
                    || (left.Id != null && right.Id != null && left.Id.SequenceEqual(right.Id)));
        }

        private void SaveLayout(ShelfLayout next)
        {
            try
            {
                if (layoutUnavailable)
                    throw new InvalidDataException("原有侧栏布局无法读取。");
                next.Save();
                shelfLayout = next;
                actionError = null;
                RebuildItems();
            }
            catch (Exception ex)
            {
                actionError = "无法保存侧栏布局：" + ex.Message;
                UpdateStatus();
            }
        }

        private void PickInstalledApp()
        {
            if (choosingItem)
                return;
            choosingItem = true;
            try
            {
                var picker = new AppPicker(this);
                if (picker.ShowDialog() == true)
                    AddItems(new[] { picker.SelectedApp });
            }
            finally { choosingItem = false; }
        }

        private void PickFiles()
        {
            if (choosingItem)
                return;
            choosingItem = true;
            try
            {
                var picker = new OpenFileDialog
                {
                    Title = "添加到桌面侧栏",
                    Filter = "所有文件 (*.*)|*.*|程序和快捷方式 (*.exe;*.lnk;*.url)|*.exe;*.lnk;*.url",
                    Multiselect = true,
                    DereferenceLinks = false
                };
                if (picker.ShowDialog(this) == true)
                    AddFiles(picker.FileNames);
            }
            finally { choosingItem = false; }
        }

        private void AddFiles(IEnumerable<string> paths)
        {
            var added = new List<DesktopItem>();
            int failed = 0;
            foreach (string path in paths)
            {
                try { added.Add(ShellDesktop.ReadPath(path)); }
                catch (Exception) { failed++; }
            }
            AddItems(added);
            if (failed != 0 && actionError == null)
            {
                actionError = failed + " 个项目无法添加";
                UpdateStatus();
            }
        }

        private void AddItems(IEnumerable<DesktopItem> added)
        {
            var next = shelfLayout.Copy();
            bool changed = false;
            foreach (var item in added)
            {
                changed |= next.Hidden.Remove(item.Path);
                if (desktopItems.Any(existing => ShelfLayout.PathComparer.Equals(existing.Path, item.Path))
                    || next.Added.Any(existing => ShelfLayout.PathComparer.Equals(existing.Path, item.Path)))
                    continue;
                next.Added.Add(item);
                changed = true;
            }
            if (changed)
                SaveLayout(next);
        }

        private void RemoveItem(DesktopItem item)
        {
            if (item == null)
                return;
            var next = shelfLayout.Copy();
            next.Added.RemoveAll(existing => ShelfLayout.PathComparer.Equals(existing.Path, item.Path));
            if (desktopItems.Any(existing => ShelfLayout.PathComparer.Equals(existing.Path, item.Path)))
                next.Hidden.Add(item.Path);
            SaveLayout(next);
        }

        private void UpdateRestoreMenu()
        {
            restoreMenu.Items.Clear();
            foreach (var item in desktopItems.Where(item => shelfLayout.Hidden.Contains(item.Path)))
            {
                var option = new MenuItem { Header = item.Name };
                option.Click += (sender, args) =>
                {
                    var next = shelfLayout.Copy();
                    next.Hidden.Remove(item.Path);
                    SaveLayout(next);
                };
                restoreMenu.Items.Add(option);
            }
            restoreMenu.IsEnabled = restoreMenu.Items.Count > 0;
        }

        private ListBoxItem ItemRow(object source)
        {
            var element = source as DependencyObject;
            return element == null ? null : ItemsControl.ContainerFromElement(items, element) as ListBoxItem;
        }

        private void StartDrag(object sender, MouseEventArgs args)
        {
            if (dragItem == null || args.LeftButton != MouseButtonState.Pressed || draggingItem)
                return;
            Point point = args.GetPosition(items);
            if (Math.Abs(point.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(point.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            draggingItem = true;
            try { DragDrop.DoDragDrop(items, new DataObject(typeof(DesktopItem), dragItem), DragDropEffects.Move); }
            finally
            {
                draggingItem = false;
                dragItem = null;
                ClearDropLine();
            }
        }

        private void TrackDrop(object sender, DragEventArgs args)
        {
            args.Handled = true;
            args.Effects = DragDropEffects.None;
            if (draggingItem && args.Data.GetDataPresent(typeof(DesktopItem)))
            {
                Point point = args.GetPosition(items);
                if (!new Rect(items.RenderSize).Contains(point))
                {
                    ClearDropLine();
                    return;
                }
                args.Effects = DragDropEffects.Move;
                ScrollDuringDrag(point);
                var row = ItemRow(args.OriginalSource);
                bool after = row != null && args.GetPosition(row).X >= row.ActualWidth / 2;
                MoveDropLine(row, after);
            }
            else if (args.Data.GetDataPresent(DataFormats.FileDrop))
                args.Effects = DragDropEffects.Copy;
        }

        private void DropItems(object sender, DragEventArgs args)
        {
            args.Handled = true;
            ClearDropLine();
            if (draggingItem && args.Data.GetDataPresent(typeof(DesktopItem))
                && new Rect(items.RenderSize).Contains(args.GetPosition(items)))
            {
                var row = ItemRow(args.OriginalSource);
                var target = row == null ? null : row.Content as DesktopItem;
                bool after = row != null && args.GetPosition(row).X >= row.ActualWidth / 2;
                ReorderItem(dragItem, target, after);
            }
            else
            {
                var paths = args.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths != null)
                    AddFiles(paths);
            }
        }

        private void ReorderItem(DesktopItem moved, DesktopItem target, bool after)
        {
            if (target != null && ShelfLayout.PathComparer.Equals(moved.Path, target.Path))
                return;
            var next = shelfLayout.Copy();
            var order = allItems.Select(item => item.Path)
                .Where(path => !ShelfLayout.PathComparer.Equals(path, moved.Path)).ToList();
            int index = target == null ? -1 : order.FindIndex(path => ShelfLayout.PathComparer.Equals(path, target.Path));
            order.Insert(index < 0 ? order.Count : index + (after ? 1 : 0), moved.Path);
            order.AddRange(next.Order.Except(order, ShelfLayout.PathComparer).ToList());
            next.Order.Clear();
            next.Order.AddRange(order);
            SaveLayout(next);
            var selected = items.Items.Cast<DesktopItem>().FirstOrDefault(item => ShelfLayout.PathComparer.Equals(item.Path, moved.Path));
            if (selected != null)
            {
                items.SelectedItem = selected;
                items.ScrollIntoView(selected);
            }
        }

        private void ScrollDuringDrag(Point point)
        {
            const double edge = 24;
            long now = Stopwatch.GetTimestamp();
            if ((point.Y >= edge && point.Y <= items.ActualHeight - edge)
                || now - lastDragScroll < Stopwatch.Frequency / 20)
                return;
            if (listScroller == null)
                listScroller = FindScroller(items);
            if (listScroller != null)
            {
                lastDragScroll = now;
                listScroller.ScrollToVerticalOffset(listScroller.VerticalOffset + (point.Y < edge ? -18 : 18));
            }
        }

        private static ScrollViewer FindScroller(DependencyObject visual)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            {
                var child = VisualTreeHelper.GetChild(visual, i);
                var scroller = child as ScrollViewer ?? FindScroller(child);
                if (scroller != null)
                    return scroller;
            }
            return null;
        }

        private void MoveDropLine(ListBoxItem row, bool after)
        {
            if (row != null && dropLine != null && dropLine.AdornedElement == row && dropLine.After == after)
                return;
            ClearDropLine();
            if (row == null)
                return;
            dropLayer = AdornerLayer.GetAdornerLayer(row);
            if (dropLayer != null)
            {
                dropLine = new DropLine(row, after);
                dropLayer.Add(dropLine);
            }
        }

        private void ClearDropLine()
        {
            if (dropLine == null)
                return;
            dropLayer.Remove(dropLine);
            dropLine = null;
            dropLayer = null;
        }

        private sealed class DropLine : Adorner
        {
            private static readonly Pen Line = new Pen((Brush)Application.Current.FindResource("FocusStroke"), 2);
            public bool After { get; private set; }

            public DropLine(UIElement row, bool after) : base(row)
            {
                After = after;
                IsHitTestVisible = false;
            }

            protected override void OnRender(DrawingContext drawing)
            {
                double x = After ? AdornedElement.RenderSize.Width - 1 : 1;
                drawing.DrawLine(Line, new Point(x, 7), new Point(x, AdornedElement.RenderSize.Height - 7));
            }
        }
    }
}
