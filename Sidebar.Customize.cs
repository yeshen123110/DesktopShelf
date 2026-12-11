using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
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
        private MenuItem restoreMenu, undoOption;
        private bool layoutUnavailable, choosingItem, draggingItem;
        private bool refreshRecycleIcon;
        private const string InternalDragFormat = "DesktopShelf.Items";
        private DesktopItem[] draggedItems;
        private readonly List<ShellDesktop.FolderMove> lastMove = new List<ShellDesktop.FolderMove>();
        private Point dragStart;
        private DropIndicator dropIndicator;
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
            undoOption = new MenuItem { Header = "撤销移动", InputGestureText = "Ctrl+Z" };
            undoOption.Click += (sender, args) => UndoMove();
            settingsMenu.Items.Insert(0, restoreMenu);
            settingsMenu.Items.Insert(0, undoOption);

            var addButton = Find<Button>("AddItem");
            var addMenu = new ContextMenu { PlacementTarget = addButton, Placement = PlacementMode.Bottom };
            var installed = new MenuItem { Header = "从已安装应用添加…" };
            installed.Click += (sender, args) => PickInstalledApp();
            var files = new MenuItem { Header = "选择程序、文件或快捷方式…" };
            files.Click += (sender, args) => PickFiles();
            var newFolder = new MenuItem { Header = "新建桌面文件夹…" };
            newFolder.Click += (sender, args) => CreateDesktopFolder();
            addMenu.Items.Add(installed);
            addMenu.Items.Add(files);
            addMenu.Items.Add(new Separator());
            addMenu.Items.Add(newFolder);
            addButton.ContextMenu = addMenu;
            addButton.Click += (sender, args) => addMenu.IsOpen = true;

            var itemMenu = new ContextMenu();
            var openFolder = new MenuItem { Header = "在资源管理器中打开文件夹" };
            openFolder.Click += (sender, args) => OpenItem(items.SelectedItem as DesktopItem, browseFolder: false);
            var locate = new MenuItem { Header = "在资源管理器中定位" };
            locate.Click += (sender, args) => ShowFileLocation(items.SelectedItem as DesktopItem);
            var remove = new MenuItem { Header = "从侧栏移除" };
            remove.Click += (sender, args) => RemoveItem(items.SelectedItem as DesktopItem);
            var emptyBin = new MenuItem { Header = "清空回收站" };
            emptyBin.Click += (sender, args) => EmptyRecycleBin();
            itemMenu.Items.Add(openFolder);
            itemMenu.Items.Add(locate);
            itemMenu.Items.Add(emptyBin);
            itemMenu.Items.Add(remove);
            items.ContextMenu = itemMenu;
            items.ContextMenuOpening += (sender, args) =>
            {
                var selected = items.SelectedItem as DesktopItem;
                args.Handled = selected == null;
                openFolder.Visibility = IsFolder(selected) ? Visibility.Visible : Visibility.Collapsed;
                emptyBin.Visibility = selected != null && ShelfLayout.PathComparer.Equals(selected.Path, ShellDesktop.RecycleBinPath)
                    ? Visibility.Visible : Visibility.Collapsed;
                remove.Visibility = CurrentFolder == null ? Visibility.Visible : Visibility.Collapsed;
                locate.Visibility = selected != null && Path.IsPathRooted(selected.Path)
                    && (File.Exists(selected.Path) || Directory.Exists(selected.Path)) ? Visibility.Visible : Visibility.Collapsed;
            };
            items.PreviewMouseRightButtonDown += (sender, args) =>
            {
                var row = ItemRow(args.OriginalSource);
                items.SelectedItem = row == null ? null : row.Content;
            };
            openMenus = new[] { settingsMenu, addMenu, itemMenu };

            items.PreviewMouseLeftButtonDown += (sender, args) =>
            {
                var row = ItemRow(args.OriginalSource);
                var item = row == null ? null : row.Content as DesktopItem;
                draggedItems = item == null ? null : DragSelection(item);
                dragStart = args.GetPosition(items);
            };
            items.PreviewMouseMove += StartDrag;
            items.PreviewMouseLeftButtonUp += (sender, args) => draggedItems = null;
            panel.AllowDrop = true;
            panel.PreviewDragOver += TrackDrop;
            panel.PreviewDragLeave += (sender, args) => ClearDropIndicator();
            panel.PreviewDrop += DropItems;
            handle.AllowDrop = true;
            handle.DragOver += (sender, args) =>
            {
                if (args.Data.GetDataPresent(DataFormats.FileDrop) && !expanded)
                    SetExpanded(true, focusSearch: false);
            };
        }

        private void RebuildItems(bool forceRefresh = false)
        {
            var next = CurrentFolder == null ? shelfLayout.Arrange(desktopItems) : folderItems;
            bool same = !forceRefresh && next.Count == allItems.Count && next.Zip(allItems, SameItem).All(equal => equal);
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

        private void CreateDesktopFolder()
        {
            if (choosingItem)
                return;

            var dialog = new Window
            {
                Title = "新建桌面文件夹", Owner = this, Width = 345,
                SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Topmost = true,
                FontFamily = FontFamily
            };
            dialog.SetResourceReference(BackgroundProperty, "PickerFill");
            dialog.SetResourceReference(ForegroundProperty, "Ink");
            var form = new StackPanel { Margin = new Thickness(18) };
            dialog.Content = form;
            form.Children.Add(new TextBlock { Text = "文件夹名称", Margin = new Thickness(0, 0, 0, 8) });
            var name = new TextBox { Text = "新建文件夹", Padding = new Thickness(8, 5, 8, 5) };
            AutomationProperties.SetName(name, "文件夹名称");
            name.SetResourceReference(BackgroundProperty, "Field");
            name.SetResourceReference(ForegroundProperty, "Ink");
            name.SetResourceReference(TextBox.CaretBrushProperty, "Ink");
            name.SetResourceReference(BorderBrushProperty, "Rim");
            form.Children.Add(name);
            var error = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(249, 179, 198)),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 0), Visibility = Visibility.Collapsed };
            form.Children.Add(error);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 13, 0, 0) };
            form.Children.Add(buttons);
            buttons.Children.Add(new Button { Content = "取消", IsCancel = true, Width = 64, Height = 33 });
            var create = new Button { Content = "创建", IsDefault = true, Width = 64, Height = 33,
                Margin = new Thickness(6, 0, 0, 0) };
            create.SetResourceReference(BackgroundProperty, "AccentFill");
            create.SetResourceReference(ForegroundProperty, "AccentInk");
            buttons.Children.Add(create);
            dialog.Loaded += (sender, args) => { name.Focus(); name.SelectAll(); };

            string path = null;
            create.Click += (sender, args) =>
            {
                try
                {
                    path = ShellDesktop.CreateFolder(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), name.Text);
                    dialog.DialogResult = true;
                }
                catch (Exception ex)
                {
                    error.Text = ex.Message;
                    error.Visibility = Visibility.Visible;
                    name.Focus();
                }
            };

            choosingItem = true;
            try
            {
                if (dialog.ShowDialog() == true)
                {
                    actionError = null;
                    search.Clear();
                    var next = shelfLayout.Copy();
                    if (next.Hidden.Remove(path))
                        SaveLayout(next);
                    RefreshAfterFileChange();
                }
            }
            finally { choosingItem = false; }
        }

        private void ShowFileLocation(DesktopItem item)
        {
            if (item == null)
                return;
            try
            {
                ShellDesktop.ShowFileLocation(item.Path);
                actionError = null;
                SetExpanded(false);
            }
            catch (Exception ex)
            {
                actionError = "无法定位：" + ex.Message;
                UpdateStatus();
            }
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

        private DesktopItem[] DragSelection(DesktopItem item)
        {
            // Snapshot before the ListBox handles the press and may reduce the selection.
            return items.SelectedItems.Contains(item)
                ? items.Items.Cast<DesktopItem>().Where(candidate => items.SelectedItems.Contains(candidate)).ToArray()
                : new[] { item };
        }

        private void StartDrag(object sender, MouseEventArgs args)
        {
            if (draggedItems == null || args.LeftButton != MouseButtonState.Pressed || draggingItem)
                return;
            Point point = args.GetPosition(items);
            if (Math.Abs(point.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(point.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            draggingItem = true;
            try { DragDrop.DoDragDrop(items, new DataObject(InternalDragFormat, "items"), DragDropEffects.Move); }
            finally
            {
                draggingItem = false;
                draggedItems = null;
                ClearDropIndicator();
            }
        }

        private void TrackDrop(object sender, DragEventArgs args)
        {
            args.Handled = true;
            args.Effects = DragDropEffects.None;
            if (draggingItem && args.Data.GetDataPresent(InternalDragFormat))
            {
                Point point = args.GetPosition(items);
                if (!new Rect(items.RenderSize).Contains(point))
                {
                    ClearDropIndicator();
                    return;
                }
                ScrollDuringDrag(point);
                var row = ItemRow(args.OriginalSource);
                var position = GetDropPosition(row, args);
                if (position != DropPosition.None)
                    args.Effects = DragDropEffects.Move;
                ShowDropIndicator(row, position);
            }
            else if (CurrentFolder == null && args.Data.GetDataPresent(DataFormats.FileDrop))
                args.Effects = DragDropEffects.Copy;
        }

        private void DropItems(object sender, DragEventArgs args)
        {
            args.Handled = true;
            args.Effects = DragDropEffects.None;
            ClearDropIndicator();
            if (draggingItem && args.Data.GetDataPresent(InternalDragFormat)
                && new Rect(items.RenderSize).Contains(args.GetPosition(items)))
            {
                var row = ItemRow(args.OriginalSource);
                var target = row == null ? null : row.Content as DesktopItem;
                var position = GetDropPosition(row, args);
                if (position == DropPosition.IntoFolder && MoveIntoFolder(draggedItems, target))
                    args.Effects = DragDropEffects.Move;
                else if (position == DropPosition.Before || position == DropPosition.After)
                {
                    ReorderItem(draggedItems[0], target, position == DropPosition.After);
                    args.Effects = DragDropEffects.Move;
                }
            }
            else if (CurrentFolder == null)
            {
                var paths = args.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths != null)
                {
                    AddFiles(paths);
                    args.Effects = DragDropEffects.Copy;
                }
            }
        }

        private DropPosition GetDropPosition(ListBoxItem row, DragEventArgs args)
        {
            bool canReorder = CurrentFolder == null && draggedItems.Length == 1;
            if (row == null)
                return canReorder ? DropPosition.After : DropPosition.None;

            double x = args.GetPosition(row).X;
            if (x >= row.ActualWidth / 4 && x <= row.ActualWidth * 3 / 4)
            {
                var target = row.Content as DesktopItem;
                var fileItems = CurrentFolder == null ? desktopItems : folderItems;
                if (IsFolder(target) && draggedItems.All(source => Path.IsPathRooted(source.Path)
                    && !ShelfLayout.PathComparer.Equals(source.Path, target.Path)
                    && fileItems.Any(item => ShelfLayout.PathComparer.Equals(item.Path, source.Path))))
                    return DropPosition.IntoFolder;
            }
            if (!canReorder)
                return DropPosition.None;
            return x >= row.ActualWidth / 2 ? DropPosition.After : DropPosition.Before;
        }

        private bool MoveIntoFolder(IEnumerable<DesktopItem> sources, DesktopItem folder)
        {
            List<ShellDesktop.FolderMove> moves;
            try
            {
                moves = ShellDesktop.PrepareFolderMoves(sources.Select(item => item.Path), folder.Path);
            }
            catch (Exception ex)
            {
                actionError = "无法移动：" + ex.Message;
                UpdateStatus();
                return false;
            }

            var moved = new List<ShellDesktop.FolderMove>();
            string error = null;
            foreach (var move in moves)
            {
                try { move.Apply(); moved.Add(move); }
                catch (Exception ex) { if (error == null) error = ex.Message; }
            }
            if (moved.Count > 0)
            {
                lastMove.Clear();
                lastMove.AddRange(moved);
                RemoveMovedEntries(new HashSet<string>(moved.Select(move => move.Source), ShelfLayout.PathComparer));
                RefreshAfterFileChange();
            }
            if (error != null)
                actionError = "已移动 " + moved.Count + " / " + moves.Count + " 项：" + error;
            UpdateStatus();
            return moved.Count > 0;
        }

        private void RemoveMovedEntries(HashSet<string> moved)
        {
            actionError = null;
            desktopItems.RemoveAll(item => moved.Contains(item.Path));
            folderItems = folderItems.Where(item => !moved.Contains(item.Path)).ToList();
            var next = shelfLayout.Copy();
            if (next.Added.RemoveAll(item => moved.Contains(item.Path)) > 0)
                SaveLayout(next);
            RebuildItems();
        }

        private void UndoMove()
        {
            int count = lastMove.Count;
            string error = null;
            for (int i = count - 1; i >= 0; i--)
            {
                try { lastMove[i].Undo(); lastMove.RemoveAt(i); }
                catch (Exception ex) { if (error == null) error = ex.Message; }
            }
            actionError = error == null ? null : "已撤销 " + (count - lastMove.Count) + " / " + count + " 项：" + error;
            if (lastMove.Count != count)
                RefreshAfterFileChange();
            UpdateStatus();
        }

        private void EmptyRecycleBin()
        {
            choosingItem = true;
            try
            {
                ShellDesktop.EmptyRecycleBin(windowHandle);
                refreshRecycleIcon = true;
                actionError = null;
                RefreshAfterFileChange();
            }
            catch (Exception ex)
            {
                actionError = "无法清空回收站：" + ex.Message;
                UpdateStatus();
            }
            finally { choosingItem = false; }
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

        private void ShowDropIndicator(ListBoxItem row, DropPosition position)
        {
            if (row != null && dropIndicator != null
                && dropIndicator.AdornedElement == row && dropIndicator.Position == position)
                return;
            ClearDropIndicator();
            if (row == null || position == DropPosition.None)
                return;
            dropLayer = AdornerLayer.GetAdornerLayer(row);
            if (dropLayer != null)
            {
                dropIndicator = new DropIndicator(row, position);
                dropLayer.Add(dropIndicator);
            }
        }

        private void ClearDropIndicator()
        {
            if (dropIndicator == null)
                return;
            dropLayer.Remove(dropIndicator);
            dropIndicator = null;
            dropLayer = null;
        }

        private enum DropPosition { None, Before, After, IntoFolder }

        private sealed class DropIndicator : Adorner
        {
            private static readonly Pen Line = new Pen((Brush)Application.Current.FindResource("FocusStroke"), 2);
            public DropPosition Position { get; private set; }

            public DropIndicator(UIElement row, DropPosition position) : base(row)
            {
                Position = position;
                IsHitTestVisible = false;
            }

            protected override void OnRender(DrawingContext drawing)
            {
                var size = AdornedElement.RenderSize;
                if (Position == DropPosition.IntoFolder)
                {
                    drawing.DrawRoundedRectangle(null, Line, new Rect(3, 3, size.Width - 6, size.Height - 6), 12, 12);
                    return;
                }
                double x = Position == DropPosition.After ? size.Width - 1 : 1;
                drawing.DrawLine(Line, new Point(x, 7), new Point(x, size.Height - 7));
            }
        }
    }
}
