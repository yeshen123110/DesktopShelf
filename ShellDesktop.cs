using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DesktopShelf
{
    internal sealed class DesktopItem
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public ImageSource Icon { get; set; }
        public byte[] Id { get; set; }
    }

    internal static class ShellDesktop
    {
        private const uint WindowCommand = 0x0111;
        private const string HiddenIconsKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
        // Explorer's desktop context-menu command for "Show desktop icons".
        private static readonly IntPtr ToggleDesktopIcons = new IntPtr(0x7402);

        public static List<DesktopItem> ReadItems()
        {
            IShellFolder desktop = null;
            IEnumIdList enumeration = null;
            var items = new List<DesktopItem>();
            var virtualNames = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            string personalPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string sharedPath = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            try
            {
                SHGetDesktopFolder(out desktop);
                // Enumerate both folders and files, applying the Explorer setting for hidden items.
                uint settings;
                SHGetSettings(out settings, 0x00000001);
                desktop.EnumObjects(IntPtr.Zero, 0x60 | ((settings & 1) != 0 ? 0x80u : 0), out enumeration);
                if (enumeration == null)
                    return items;
                using (var userIcons = Registry.CurrentUser.OpenSubKey(HiddenIconsKey))
                using (var defaultIcons = Registry.LocalMachine.OpenSubKey(HiddenIconsKey))
                {
                    while (true)
                    {
                        IntPtr id;
                        uint fetched;
                        int result = enumeration.Next(1, out id, out fetched);
                        Marshal.ThrowExceptionForHR(result);
                        if (fetched == 0)
                            break;
                        try
                        {
                            string path;
                            string name;
                            SHGetNameFromIDList(id, 0x80028000, out path); // SIGDN_DESKTOPABSOLUTEPARSING
                            SHGetNameFromIDList(id, 0, out name);
                            if (path.StartsWith("::{", StringComparison.Ordinal))
                            {
                                string clsid = path.Substring(2);
                                object visibility = userIcons == null ? null : userIcons.GetValue(clsid);
                                if (visibility == null && defaultIcons != null)
                                    visibility = defaultIcons.GetValue(clsid);
                                if (Equals(visibility, 1) || !virtualNames.Add(name))
                                    continue;
                            }
                            else
                            {
                                string parent = Path.GetDirectoryName(path);
                                if (!string.Equals(parent, personalPath, StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(parent, sharedPath, StringComparison.OrdinalIgnoreCase))
                                    continue;
                            }
                            items.Add(ReadItem(id, name, path));
                        }
                        finally
                        {
                            Marshal.FreeCoTaskMem(id);
                        }
                    }
                }
            }
            finally
            {
                Release(enumeration);
                Release(desktop);
            }
            items.Sort((left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name));
            return items;
        }

        public static DesktopItem ReadPath(string path)
        {
            IntPtr id;
            SHParseDisplayName(path, IntPtr.Zero, out id, 0, IntPtr.Zero);
            try
            {
                string name;
                SHGetNameFromIDList(id, 0, out name);
                return ReadItem(id, name, path);
            }
            finally { Marshal.FreeCoTaskMem(id); }
        }

        public static List<DesktopItem> ReadApps()
        {
            IntPtr parent;
            SHParseDisplayName("shell:AppsFolder", IntPtr.Zero, out parent, 0, IntPtr.Zero);
            IShellFolder folder = null;
            IEnumIdList enumeration = null;
            var apps = new List<DesktopItem>();
            try
            {
                var folderId = typeof(IShellFolder).GUID;
                SHBindToObject(IntPtr.Zero, parent, IntPtr.Zero, ref folderId, out folder);
                folder.EnumObjects(IntPtr.Zero, 0x60, out enumeration);
                if (enumeration == null)
                    return apps;
                while (true)
                {
                    IntPtr relative;
                    uint fetched;
                    Marshal.ThrowExceptionForHR(enumeration.Next(1, out relative, out fetched));
                    if (fetched == 0)
                        break;
                    IntPtr id = ILCombine(parent, relative);
                    try
                    {
                        if (id == IntPtr.Zero)
                            throw new OutOfMemoryException();
                        string path, name;
                        SHGetNameFromIDList(id, 0x80028000, out path);
                        SHGetNameFromIDList(id, 0, out name);
                        if (!path.StartsWith("::", StringComparison.Ordinal)
                            && !path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
                            && !Path.IsPathRooted(path))
                            path = @"shell:AppsFolder\" + path;
                        apps.Add(ReadItem(id, name, path));
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(id);
                        Marshal.FreeCoTaskMem(relative);
                    }
                }
            }
            finally
            {
                Release(enumeration);
                Release(folder);
                Marshal.FreeCoTaskMem(parent);
            }
            apps.Sort((left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name));
            return apps;
        }

        private static DesktopItem ReadItem(IntPtr id, string name, string path)
        {
            var bytes = new byte[ILGetSize(id)];
            Marshal.Copy(id, bytes, 0, bytes.Length);
            var item = new DesktopItem { Name = name, Path = path, Id = bytes };
            ShellFileInfo info;
            SHGetFileInfo(id, 0, out info, Marshal.SizeOf(typeof(ShellFileInfo)), 0x00000100 | 0x00000008);
            if (info.Icon != IntPtr.Zero)
            {
                try
                {
                    item.Icon = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    item.Icon.Freeze();
                }
                finally
                {
                    DestroyIcon(info.Icon);
                }
            }
            return item;
        }

        public static void Open(DesktopItem item)
        {
            if (item.Id == null)
                item = ReadPath(item.Path);
            IntPtr id = Marshal.AllocCoTaskMem(item.Id.Length);
            try
            {
                Marshal.Copy(item.Id, 0, id, item.Id.Length);
                var info = new ShellExecuteInfo
                {
                    Size = Marshal.SizeOf(typeof(ShellExecuteInfo)),
                    Mask = 0x0000000C | 0x00000100 | 0x00000400, // Invoke PIDL, wait for DDE, suppress Shell errors.
                    Id = id,
                    Show = 1
                };
                if (!ShellExecuteEx(ref info))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                Marshal.FreeCoTaskMem(id);
            }
        }

        public static bool? IconsVisible()
        {
            IntPtr list;
            FindDesktopView(out list);
            return list == IntPtr.Zero ? (bool?)null : IsWindowVisible(list);
        }

        public static bool SetIconsVisible(bool visible)
        {
            IntPtr list;
            IntPtr view = FindDesktopView(out list);
            if (list == IntPtr.Zero)
                return false;
            if (IsWindowVisible(list) == visible)
                return true;
            IntPtr result;
            if (SendMessageTimeout(view, WindowCommand, ToggleDesktopIcons, IntPtr.Zero, 2, 700, out result) == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return IsWindowVisible(list) == visible;
        }

        private static IntPtr FindDesktopView(out IntPtr list)
        {
            var view = FindWindowEx(GetShellWindow(), IntPtr.Zero, "SHELLDLL_DefView", null);
            if (view == IntPtr.Zero)
            {
                IntPtr worker = IntPtr.Zero;
                while ((worker = FindWindowEx(IntPtr.Zero, worker, "WorkerW", null)) != IntPtr.Zero)
                {
                    view = FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (view != IntPtr.Zero)
                        break;
                }
            }
            list = view == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(view, IntPtr.Zero, "SysListView32", null);
            return view;
        }

        private static void Release(object value)
        {
            if (value != null)
                Marshal.ReleaseComObject(value);
        }

        [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellFolder
        {
            void ParseDisplayName();
            void EnumObjects(IntPtr window, uint flags, out IEnumIdList enumeration);
        }

        [ComImport, Guid("000214F2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumIdList
        {
            [PreserveSig] int Next(uint count, out IntPtr item, out uint fetched);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellFileInfo
        {
            public IntPtr Icon;
            public int IconIndex;
            public uint Attributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellExecuteInfo
        {
            public int Size;
            public uint Mask;
            public IntPtr Window;
            public string Verb, File, Parameters, Directory;
            public int Show;
            public IntPtr Instance, Id;
            public string Class;
            public IntPtr ClassKey;
            public uint HotKey;
            public IntPtr Icon, Process;
        }

        [DllImport("shell32.dll", PreserveSig = false)]
        private static extern void SHGetDesktopFolder(out IShellFolder folder);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHParseDisplayName(string name, IntPtr bindContext, out IntPtr id, uint mask, IntPtr attributes);
        [DllImport("shell32.dll", PreserveSig = false)]
        private static extern void SHBindToObject(IntPtr parent, IntPtr id, IntPtr bindContext,
            ref Guid interfaceId, out IShellFolder folder);
        [DllImport("shell32.dll")]
        private static extern IntPtr ILCombine(IntPtr parent, IntPtr child);
        [DllImport("shell32.dll")]
        private static extern void SHGetSettings(out uint settings, uint mask);
        [DllImport("shell32.dll", PreserveSig = false)]
        private static extern void SHGetNameFromIDList(IntPtr id, uint format, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        [DllImport("shell32.dll")]
        private static extern int ILGetSize(IntPtr id);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(IntPtr id, uint attributes, out ShellFileInfo info, int size, uint flags);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ShellExecuteEx(ref ShellExecuteInfo info);
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out IntPtr result);
    }
}
